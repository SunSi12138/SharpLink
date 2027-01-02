using Exhausted = SharpLink.Abstractions.SharpLinkErrorDetails.ResourceExhausted;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    [Arguments(Exhausted.ServerDecodeConcurrency)]
    [Arguments(Exhausted.ServerRetainedCompressedBytes)]
    [Arguments(Exhausted.ServerDecodedBytes)]
    public async Task DecodeBudgetRejectionIdentifiesTheSharedLimitAcrossSessionsAndDirections(ushort detail)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        // Each encoded item fits alone. Two items exceed exactly one node limit.
        var limits = detail switch
        {
            Exhausted.ServerDecodeConcurrency => new NodeLimits { MaxDecoders = 1 },
            Exhausted.ServerRetainedCompressedBytes => new NodeLimits { MaxCompressedBytes = 64 },
            Exhausted.ServerDecodedBytes => new NodeLimits { MaxExpandedBytes = 8192 },
            _ => throw new ArgumentOutOfRangeException(nameof(detail))
        };
        var decoder = new PausedItemDecoder(ct);
        var pipe = "n5-decode-budget-" + Guid.NewGuid().ToString("N");
        var accepted = new TaskCompletionSource<PeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api")
            .ConfigureRuntime(b => b.Configure(o => o.Compression.Providers.Add(new TestCompressionProvider())))
            .OnPeerConnected(peer => { accepted.TrySetResult(peer); return default; }).Build();
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("dial", pipe).AllowAnonymous("dial")
            .ConfigureRuntime(b => b.Configure(o => o.Compression.Providers.Add(decoder))).UseLimits(limits).Build();
        await using var first = await server.CreateServiceAsync<ICompressionService>(
            new CompressionService(), Expose.On("api"), ct);
        await using var second = await client.CreateServiceAsync<ICompressionService>(
            new CompressionService(), Expose.On("dial"), ct);
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var forward = await client.OpenSessionAsync("dial", ct);
        var reverse = await accepted.Task.WaitAsync(ct);
        var holder = await client.OpenSessionAsync("dial", ct);
        var payload = Enumerable.Repeat((byte)42, 4096).ToArray();
        var callback = reverse.GetProxy<ICompressionService>();
        var proxy = forward.GetProxy<ICompressionService>();
        await using var output = holder.GetProxy<ICompressionService>()
            .DownloadBytesAsync(1, payload.Length).GetAsyncEnumerator(ct);

        static async Task<ushort> RejectionDetailAsync(Task operation)
        {
            try { await operation; }
            catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.ResourceExhausted)
            {
                return error.DetailCode;
            }
            throw new InvalidOperationException("The decoder exceeded its node budget.");
        }

        ushort requestDetail, itemDetail;
        var pending = output.MoveNextAsync().AsTask();
        try
        {
            await decoder.Entered.Task.WaitAsync(ct);
            var held = client.CompressionSnapshot;
            Check(held is { ActiveDecoders: 1, CompressedBytes: > 32 and <= 64, ExpandedBytes: 4100 } &&
                holder.ReservedStreamBytes > 0, "The first item did not retain its physical reservations.");

            // An inbound request carries the detail back in its response. A
            // local download must see the same detail on its own reader.
            requestDetail = await RejectionDetailAsync(callback.EchoBytesAsync(payload).AsTask().WaitAsync(ct));
            Check(client.CompressionSnapshot == held, "The rejected request changed the first decoder's reservations.");
            await using var rejected = proxy.DownloadBytesAsync(1, payload.Length).GetAsyncEnumerator(ct);
            itemDetail = await RejectionDetailAsync(rejected.MoveNextAsync().AsTask().WaitAsync(ct));
            Check(client.CompressionSnapshot == held && forward.ReservedStreamBytes == 0 &&
                holder.ReservedStreamBytes > 0, "The rejected item retained credit or released the active decoder.");
            Check(await holder.SetResponseCompressionAsync(false, ct) == 1, "Decode blocked control traffic.");
        }
        finally { decoder.Release.TrySetResult(); }

        Check(await pending.WaitAsync(ct) && output.Current.SequenceEqual(payload) && !await output.MoveNextAsync(),
            "Budget rejection damaged the first download.");
        Check(client.CompressionSnapshot == default && holder.ReservedStreamBytes == 0,
            "The active decoder did not return its reservations.");
        Check((await callback.EchoBytesAsync(payload).AsTask().WaitAsync(ct)).SequenceEqual(payload),
            "The callback did not recover after the decoder returned.");
        foreach (var node in new[] { client, server })
            Check(node.CompressionSnapshot is { ActiveDecoders: 0, CompressedBytes: 0, ExpandedBytes: 0 },
                "The recovered callback leaked a decode reservation.");
        Check(requestDetail == detail && itemDetail == detail,
            $"Expected decode budget detail {detail}, received {requestDetail} for the request and {itemDetail} for the item.");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DuplexChoosesCompressionPerItemAtTheWireSavingsBoundaries(bool negotiated)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var pipe = "n5-duplex-compression-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api")
            .ConfigureRuntime(b => b.Configure(o => o.Compression.Providers.Add(new TestCompressionProvider()))).Build();
        var builder = SharpLinkNode.CreateBuilder().DialPipe("dial", pipe).AllowAnonymous("dial");
        if (negotiated)
            builder.ConfigureRuntime(b => b.Configure(o => o.Compression.Providers.Add(new TestCompressionProvider())));
        await using var client = builder.Build();
        await using var service = await server.CreateServiceAsync<ICompressionService>(
            new CompressionService(), Expose.On("api"), ct);
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var peer = await client.OpenSessionAsync("dial", ct);
        Check((peer.CompressionProfile != null) == negotiated, "Unexpected compression negotiation.");
        if (!negotiated)
        {
            await ExpectAsync<SharpLinkException>(() => peer.SetResponseCompressionAsync(true, ct).AsTask(),
                e => e.Code == SharpLinkErrorCode.FailedPrecondition);
            Check(await peer.SetResponseCompressionAsync(false, ct) == 1, "Raw mode could not acknowledge a disabled preference.");
        }
        // These byte[] lengths add three runs. RLE costs 8 + 2 per run, plus a 5-byte envelope.
        static byte[] Runs(int count, int runs) =>
            Enumerable.Range(0, count).Select(i => (byte)(1 + (i * runs / count) % 2)).ToArray();

        var random = new byte[4096];
        new Random(529).NextBytes(random);
        (byte[] Payload, int Saved)[] items =
        [
            (new byte[1019], 0),      // 1023 bytes including the length
            (new byte[1020], 997),    // 1024, seven runs including the length
            (Runs(1020, 471), 0),     // 63 bytes saved
            (Runs(1021, 471), 64),    // 64 bytes saved
            (random, 0),
            (Runs(2015, 950), 0),     // 100 / 2019 < 5%
            (Runs(2016, 950), 101)    // 101 / 2020 = 5%
        ];
        async IAsyncEnumerable<byte[]> SendAsync()
        {
            yield return items[0].Payload;
            // Subsequent items retain the policy captured by this attempt.
            await client.UpdateCompressionAsync(new() { Enabled = false }, cancellationToken: ct);
            for (int i = 1; i < items.Length; i++) yield return items[i].Payload;
        }

        var proxy = peer.GetProxy<ICompressionService>();
        await using var stream = proxy.DuplexBytesAsync(SendAsync()).GetAsyncEnumerator(ct);
        int compressed = 0, saved = 0;
        foreach (var item in items)
        {
            Check(await stream.MoveNextAsync() && stream.Current.SequenceEqual(item.Payload), "Wrong duplex item or order.");
            if (negotiated && item.Saved != 0)
            {
                compressed++;
                saved += item.Saved;
            }
            Check(client.CompressionSnapshot == new NodeCompressionSnapshot(0, 0, 0, compressed, 0, saved) &&
                server.CompressionSnapshot == new NodeCompressionSnapshot(0, 0, 0, 0, compressed, saved) &&
                peer.ReservedStreamBytes == 0, $"Wrong compression choice or retained capacity at {item.Payload.Length} bytes.");
        }
        Check(!await stream.MoveNextAsync() && peer.IsActive, "Unexpected duplex terminal.");
        var next = await proxy.EchoBytesAsync(items[1].Payload).AsTask().WaitAsync(ct);
        Check(next.SequenceEqual(items[1].Payload) &&
            client.CompressionSnapshot == new NodeCompressionSnapshot(0, 0, 0, compressed, 0, saved) &&
            server.CompressionSnapshot.CompressedResponses == compressed + (negotiated ? 1 : 0),
            "The updated policy did not apply to the next request independently of responses.");
    }

    private sealed class IncompleteDecoder(bool stopped) : ISharpLinkCompressionProvider
    {
        public string WireProfile => "test.rle/v1";
        public bool TryCompress(ReadOnlySequence<byte> input, IBufferWriter<byte> output, int maxOutputBytes,
            CancellationToken cancellationToken = default) => throw new InvalidOperationException("Unexpected encoding.");

        public void Decompress(ReadOnlySequence<byte> input, IBufferWriter<byte> output, int maxOutputBytes,
            CancellationToken cancellationToken = default)
        {
            output.Write(new byte[maxOutputBytes - 1]);
            ObjectDisposedException.ThrowIf(stopped, this);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task StoppedOrShortDecoderReleasesTheItemWithoutTryingAnotherProfile(bool stopped)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var pipe = "n5-short-decode-" + Guid.NewGuid().ToString("N");
        // v2 would successfully decode the same RLE bytes if retried.
        using var serverContext = new SharpLinkRuntimeContextBuilder().Configure(o =>
        {
            o.Compression.Providers.Add(new TestCompressionProvider("test.rle/v2"));
            o.Compression.Providers.Add(new TestCompressionProvider());
        }).Build();
        using var clientContext = new SharpLinkRuntimeContextBuilder().Configure(o =>
        {
            o.Compression.Providers.Add(new IncompleteDecoder(stopped));
            o.Compression.Providers.Add(new TestCompressionProvider("test.rle/v2"));
        }).Build();
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api")
            .UseRuntimeContext(serverContext).Build();
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("dial", pipe).AllowAnonymous("dial")
            .UseRuntimeContext(clientContext).Build();
        await using var service = await server.CreateServiceAsync<ICompressionService>(
            new CompressionService(), Expose.On("api"), ct);
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var peer = await client.OpenSessionAsync("dial", ct);
        Check(peer.CompressionProfile == "test.rle/v1", "The negotiated profile was not deterministic.");
        var proxy = peer.GetProxy<ICompressionService>();
        await using var failed = proxy.DownloadBytesAsync(1, 4096).GetAsyncEnumerator(ct);
        await ExpectAsync<SharpLinkException>(() => failed.MoveNextAsync().AsTask().WaitAsync(ct),
            e => e.Code == SharpLinkErrorCode.DataLoss &&
                (stopped ? e.InnerException is ObjectDisposedException : e.InnerException is InvalidDataException));
        Check(client.CompressionSnapshot == default && peer.ReservedStreamBytes == 0 &&
            server.CompressionSnapshot.CompressedResponses == 1, "Failed decode leaked its item or replayed the response.");
        await peer.SetResponseCompressionAsync(false, ct);
        await using var raw = proxy.DownloadBytesAsync(1, 4096).GetAsyncEnumerator(ct);
        Check(await raw.MoveNextAsync() && raw.Current.SequenceEqual(Enumerable.Repeat((byte)42, 4096)) &&
            !await raw.MoveNextAsync() && peer.IsActive && peer.ReservedStreamBytes == 0,
            "A fresh raw stream could not reuse the failed stream's capacity.");
    }
}
