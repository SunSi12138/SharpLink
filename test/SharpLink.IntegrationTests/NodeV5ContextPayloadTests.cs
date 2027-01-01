namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    private sealed class SnapshotWave(SharpLinkRuntimeContext context) : ISnapshotUpload
    {
        private readonly TaskCompletionSource<int> _peak = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _arrived;
        internal int ActiveBytes;
        internal Task<int> PeakBytes => _peak.Task;

        public async ValueTask<int> UploadAsync(IAsyncEnumerable<SnapshotParent> items, CancellationToken cancellationToken)
        {
            var codec = (IRpcSizedCodec<SnapshotParent>)context.Codecs.GetCodec<SnapshotParent>();
            await foreach (var item in items.WithCancellation(cancellationToken))
            {
                Check(item.Child.Text == "leaf" && codec.CanExactSize, "Missing nested DTO or sized codec.");
                Check(codec.TryGetEncodedSize(item, out var size, out var snapshot) && snapshot != null,
                    "Generated codec did not capture the DTO.");
                try
                {
                    var writer = context.Buffers.Rent();
                    try
                    {
                        codec.SerializeSized(item, writer, size, snapshot);
                        Check(writer.WrittenCount == size, "The DTO did not match its exact size.");
                        Interlocked.Add(ref ActiveBytes, writer.WrittenCount);
                        if (Interlocked.Increment(ref _arrived) == 6) _peak.TrySetResult(Volatile.Read(ref ActiveBytes));
                        try { await _peak.Task.WaitAsync(cancellationToken); }
                        finally { Interlocked.Add(ref ActiveBytes, -writer.WrittenCount); }
                        return size;
                    }
                    finally { context.Buffers.Return(writer); }
                }
                finally { codec.ReleaseSnapshot(snapshot); }
            }
            throw new InvalidOperationException("Missing stream item.");
        }
    }

    [Test]
    [Arguments(0)]
    [Arguments(1024 * 1024)]
    public async Task SixLiveGeneratedDtosCanExceedTheSharedIdleSnapshotLimit(int budget)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        using var runtime = new SharpLinkRuntimeContextBuilder().Configure(o => o.MaxPooledDtoSnapshotBytes = budget).Build();
        var pipe = "n5-dtos-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().UseRuntimeContext(runtime)
            .ListenPipe("api", pipe).AllowAnonymous("api").Build();
        await using var client = SharpLinkNode.CreateBuilder().UseRuntimeContext(runtime)
            .DialPipe("hub", pipe).AllowAnonymous("hub").Build();
        var wave = new SnapshotWave(runtime);
        await using var forward = await server.CreateServiceAsync<ISnapshotUpload>(wave, Expose.On("api"), ct);
        await using var reverse = await client.CreateServiceAsync<ISnapshotUpload>(wave, Expose.On("hub"), ct);
        runtime.Dispose();
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var clients = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => client.OpenSessionAsync("hub", ct)));
        while (server.Peers.Sessions.Count < 3) await Task.Delay(1, ct);
        int closed = 0;
        var calls = clients.Concat(server.Peers.Sessions)
            .Select(peer => peer.GetProxy<ISnapshotUpload>().UploadAsync(Input(), ct).AsTask());
        var sizes = await Task.WhenAll(calls).WaitAsync(ct);
        while (Volatile.Read(ref closed) < 6) await Task.Delay(1, ct);
        var peak = await wave.PeakBytes.WaitAsync(ct);
        var pool = ((IRpcSnapshotPoolProvider)runtime.Codecs).SnapshotPools;
        var idle = budget - (pool?.Remaining ?? 0);
        Check(closed == 6, "Early stream completion released an input producer twice.");
        Check(peak == sizes.Sum() && peak > 1024 * 1024 && wave.ActiveBytes == 0,
            $"Active encoded DTO bytes did not drain from their six-call peak of {peak}.");
        Check(budget == 0 ? pool == null : idle > 0 && idle <= budget,
            $"Shared idle snapshot bytes {idle} exceeded the budget or the codec skipped retention.");

        async IAsyncEnumerable<SnapshotParent> Input()
        {
            try
            {
                await Task.Yield();
                yield return new SnapshotParent { Text = new string('x', 128 * 1024), Child = new() { Text = "leaf" } };
                // The upload handler ends its input after one item.
                yield return new SnapshotParent { Text = "unused" };
            }
            finally { Interlocked.Increment(ref closed); }
        }
    }
}
