namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task DownloadKeepsItsCompressionDecisionAcrossLiveUpdates(bool reverse, bool peerPreference)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var provider = new DownloadCompressionProbe();
        using var runtime = new SharpLinkRuntimeContextBuilder()
            .Configure(options => options.Compression.Providers.Add(provider)).Build();
        var pipe = "n5-compression-" + Guid.NewGuid().ToString("N");
        var accepted = new TaskCompletionSource<PeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api")
            .UseRuntimeContext(runtime).OnPeerConnected(peer => { accepted.TrySetResult(peer); return default; }).Build();
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("dial", pipe).AllowAnonymous("dial")
            .UseRuntimeContext(runtime).Build();
        var sender = reverse ? client : server;
        var receiver = reverse ? server : client;
        await using var registration = await sender.CreateServiceAsync<ICompressionService>(
            new CompressionService(), Expose.On(reverse ? "dial" : "api"), ct);
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var outbound = await client.ConnectAsync("dial", ct);
        var inbound = await accepted.Task.WaitAsync(ct);
        var peer = reverse ? inbound : outbound;
        Check(peer.CompressionProfile == provider.WireProfile, "Download compression was not negotiated.");
        var service = peer.GetProxy<ICompressionService>();
        const int size = 4096;
        var payload = Enumerable.Repeat((byte)0x2a, size).ToArray();
        int compressedItems = 0;

        async Task UpdateAsync(bool enabled, long revision)
        {
            if (!peerPreference)
            {
                var receipt = await sender.UpdateCompressionAsync(new() { MinimumPayloadBytes = enabled ? 1024 : size * 2 },
                    responses: true, expectedRevision: revision - 1, cancellationToken: ct);
                Check(receipt.Revision == revision, "The response compression update was not acknowledged.");
                return;
            }

            // Either control update may be applied first. Replay it after
            // both receipts to force a stale delivery regardless of scheduling.
            long latest = 2 * revision;
            var first = peer.SetResponseCompressionAsync(!enabled, ct).AsTask();
            var second = peer.SetResponseCompressionAsync(enabled, ct).AsTask();
            var replies = await Task.WhenAll(first, second).WaitAsync(ct);
            Check((replies[0] == latest - 1 || replies[0] == latest) && replies[1] == latest,
                "Concurrent preferences did not acknowledge the effective revision.");

            Task<byte[]> ReplayAsync(long version, bool allow)
                => peer.QueryAsync(6, [.. I64(version), (byte)(allow ? 1 : 0)], ct);

            Check((await ReplayAsync(latest - 1, !enabled)).SequenceEqual(I64(latest)) &&
                (await ReplayAsync(latest, enabled)).SequenceEqual(I64(latest)),
                "A late or repeated preference changed the effective revision.");
            await ExpectAsync<SharpLinkException>(() => ReplayAsync(latest, !enabled),
                e => e.Code == SharpLinkErrorCode.ProtocolViolation);
        }

        async Task ReadAsync(IAsyncEnumerator<byte[]> stream, int count, bool compressed)
        {
            for (int i = 0; i < count; i++)
            {
                Check(await stream.MoveNextAsync() && stream.Current.SequenceEqual(payload), "Download item lost or damaged.");
                if (compressed) compressedItems++;
                Check(provider.Decoded == compressedItems && provider.Savings > 0,
                    "The decoder saw a different encoding from the one selected at call start.");
                Check(sender.CompressionSnapshot == new NodeCompressionSnapshot(0, 0, 0, 0, compressedItems, provider.Savings),
                    "The response compression totals disagree with the received items.");
                Check(receiver.CompressionSnapshot == default && peer.ReservedStreamBytes == 0,
                    "A paused download held decode or stream capacity, or compressed a small request.");
            }
        }

        // Each byte[] item needs fresh credit. Pausing here leaves the rest of
        // the download unencoded until after the update is acknowledged.
        await using var initial = service.DownloadBytesAsync(64, size).GetAsyncEnumerator(ct);
        await ReadAsync(initial, 16, true);
        await UpdateAsync(false, 1);
        await using var raw = service.DownloadBytesAsync(32, size).GetAsyncEnumerator(ct);
        await ReadAsync(raw, 16, false);
        await ReadAsync(initial, 16, true);
        await UpdateAsync(true, 2);
        await using var restored = service.DownloadBytesAsync(4, size).GetAsyncEnumerator(ct);
        await ReadAsync(restored, 4, true);
        await ReadAsync(raw, 16, false);
        await ReadAsync(initial, 32, true);
        Check(!await restored.MoveNextAsync() && !await raw.MoveNextAsync() && !await initial.MoveNextAsync(),
            "A download did not terminate at its declared count.");
        Check(sender.CompressionSnapshot == new NodeCompressionSnapshot(0, 0, 0, 0, 68, provider.Savings) &&
            receiver.CompressionSnapshot == default && peer.ReservedStreamBytes == 0 && peer.IsActive,
            "The terminal frames changed compression totals or failed to release capacity.");
    }

    private sealed class DownloadCompressionProbe : ISharpLinkCompressionProvider
    {
        private readonly TestCompressionProvider _codec = new();
        public string WireProfile => _codec.WireProfile;
        internal int Decoded;
        internal long Savings;

        public bool TryCompress(ReadOnlySequence<byte> input, IBufferWriter<byte> output, int maxOutputBytes,
            CancellationToken cancellationToken = default)
            => _codec.TryCompress(input, output, maxOutputBytes, cancellationToken);

        public void Decompress(ReadOnlySequence<byte> input, IBufferWriter<byte> output, int maxOutputBytes,
            CancellationToken cancellationToken = default)
        {
            _codec.Decompress(input, output, maxOutputBytes, cancellationToken);
            // Include the compression marker and expanded-length field in the wire cost.
            Interlocked.Add(ref Savings, maxOutputBytes - input.Length - 5);
            Interlocked.Increment(ref Decoded);
        }
    }
}
