using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    private sealed class InterruptedProvider(bool encode, Action interrupt) : ISharpLinkCompressionProvider
    {
        private readonly TestCompressionProvider _codec = new();
        private Action? _interrupt = interrupt;
        public string WireProfile => _codec.WireProfile;
        internal int Encodes, Decodes;

        public bool TryCompress(ReadOnlySequence<byte> input, IBufferWriter<byte> output, int maxOutputBytes,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Encodes);
            var encoded = _codec.TryCompress(input, output, maxOutputBytes, cancellationToken);
            if (encode) Interlocked.Exchange(ref _interrupt, null)?.Invoke();
            return encoded;
        }

        public void Decompress(ReadOnlySequence<byte> input, IBufferWriter<byte> output, int maxOutputBytes,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Decodes);
            _codec.Decompress(input, output, maxOutputBytes, cancellationToken);
            if (!encode) Interlocked.Exchange(ref _interrupt, null)?.Invoke();
        }
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task ProviderPrivateCancellationFailsOnlyItsOwnPayload(bool encode, bool response)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        // Stop after writing a complete candidate. Neither side has cancelled the RPC.
        var provider = new InterruptedProvider(encode, () => throw new OperationCanceledException(new CancellationToken(true)));
        using var runtime = new SharpLinkRuntimeContextBuilder()
            .Configure(o => o.Compression.Providers.Add(provider)).Build();
        var pipe = "n5-provider-stop-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api")
            .UseRuntimeContext(runtime).Build();
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("dial", pipe).AllowAnonymous("dial")
            .UseLimits(new() { MaxIdempotentAttempts = 3 }).UseRuntimeContext(runtime).Build();
        await using var counter = new Counter(0);
        var handler = new ObservedRead { Callback = counter };
        await using var service = await server.CreateServiceAsync<IObservedRead>(handler, Expose.On("api"), ct);
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var peer = await client.OpenSessionAsync("dial", ct);
        var proxy = peer.GetProxy<IObservedRead>();
        async Task<int> InvokeAsync() => response ? (await proxy.Load(ct)).Length : await proxy.Read(new byte[4096], ct);

        var code = encode ? SharpLinkErrorCode.Internal : SharpLinkErrorCode.DataLoss;
        var local = encode != response;
        await ExpectAsync<SharpLinkException>(() => InvokeAsync().WaitAsync(ct),
            e => e.Code == code && (!local || e.InnerException is OperationCanceledException));
        var executed = response ? 1 : 0;
        var completedEncodes = encode ? 0 : 1;
        Check(handler.Executions == executed && provider.Encodes == 1 && provider.Decodes == completedEncodes,
            "A stopped provider submitted incomplete bytes, delivered a failed decode or replayed a call.");
        var sender = response ? server : client;
        var receiver = response ? client : server;
        Check(receiver.CompressionSnapshot == default &&
            (response ? sender.CompressionSnapshot.CompressedResponses : sender.CompressionSnapshot.CompressedRequests)
                == completedEncodes, "A provider failure retained its expansion or counted an unpublished candidate.");
        Check(await InvokeAsync().WaitAsync(ct) == 4096 && handler.Executions == executed + 1 &&
            provider.Encodes == 2 && provider.Decodes == completedEncodes + 1 &&
            receiver.CompressionSnapshot == default && peer.IsActive, "The negotiated provider did not recover.");
    }

    [Test]
    public async Task ExpiredCompressionCandidateReturnsBothWritersWithoutRecordingSavings()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var clock = new ManualTimeProvider();
        var limit = TimeSpan.FromSeconds(1);
        var provider = new InterruptedProvider(true, () => clock.Advance(limit));
        using var runtime = new SharpLinkRuntimeContextBuilder().UseTimeProvider(clock)
            .ConfigureBufferPool(o => o.MaxPooledWriters = 2)
            .Configure(o => o.Compression.Providers.Add(provider)).Build();
        var pipe = "n5-late-encode-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api")
            .ConfigureRuntime(b => b.Configure(o => o.Compression.Providers.Add(new TestCompressionProvider()))).Build();
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("dial", pipe).AllowAnonymous("dial")
            .UseLimits(new() { CallTimeout = limit }).UseRuntimeContext(runtime).Build();
        await using var counter = new Counter(0);
        var handler = new ObservedRead { Callback = counter };
        await using var service = await server.CreateServiceAsync<IObservedRead>(handler, Expose.On("api"), ct);
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var peer = await client.OpenSessionAsync("dial", ct);
        var handle = peer.CreateProxy<IObservedRead>();
        await handle.PrepareAsync(TimeSpan.FromSeconds(5), ct);

        // The retained serialized request and temporary compressed candidate need distinct writers.
        var buffers = runtime.Buffers;
        var first = buffers.Rent();
        var second = buffers.Rent();
        buffers.Return(first);
        buffers.Return(second);
        var payload = new byte[PeerPayload.Threshold];
        await ExpectAsync<SharpLinkException>(() => handle.Service.Read(payload, ct).AsTask().WaitAsync(ct),
            e => e.Code == SharpLinkErrorCode.DeadlineExceeded);
        Check(provider.Encodes == 1 && handler.Executions == 0 && client.CompressionSnapshot == default &&
            buffers.CountRetainedCopiesForTests(first) == 1 && buffers.CountRetainedCopiesForTests(second) == 1,
            "Expired encoding retained a writer, counted savings or reached the handler.");
        Check(await handle.Service.Read(payload, ct) == payload.Length && handler.Executions == 1 &&
            client.CompressionSnapshot is { CompressedRequests: 1, SavedBytes: > 0 } &&
            server.CompressionSnapshot == default, "A fresh attempt could not reuse the compression capacity.");
    }
}
