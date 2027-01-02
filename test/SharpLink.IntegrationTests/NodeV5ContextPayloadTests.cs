namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    private sealed class SnapshotWave(SharpLinkRuntimeContext context, SnapshotParent expected, Func<int> readIdle) : ISnapshotUpload
    {
        internal volatile SnapshotRound Round = new(readIdle);

        public async ValueTask<int> UploadAsync(IAsyncEnumerable<SnapshotParent> items, CancellationToken cancellationToken)
        {
            var round = Round;
            var codec = (IRpcSizedCodec<SnapshotParent>)context.Codecs.GetCodec<SnapshotParent>();
            await foreach (var item in items.WithCancellation(cancellationToken))
            {
                Check(item.Text == expected.Text && item.Child.Text == expected.Child.Text && codec.CanExactSize, "Invalid nested DTO.");
                await round.WaitForInputsAsync(cancellationToken);
                Check(codec.TryGetEncodedSize(item, out var size, out var snapshot) && snapshot != null, "Missing DTO capture.");
                try
                {
                    var writer = context.Buffers.Rent();
                    Interlocked.Add(ref round.ActiveBytes, size);
                    try
                    {
                        codec.SerializeSized(item, writer, size, snapshot);
                        Check(writer.WrittenCount == size, "The DTO did not match its exact size.");
                        await round.HoldAsync(writer, cancellationToken);
                        return size;
                    }
                    finally
                    {
                        context.Buffers.Return(writer);
                        Interlocked.Add(ref round.ActiveBytes, -size);
                    }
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
        // A sibling can still read the shared counter after the root scope closes.
        using var pool = ((IRpcSnapshotPoolProvider)runtime.Codecs).SnapshotPools?.CreateSibling();
        int IdleBytes() => budget - (pool?.Remaining ?? 0);
        Check(IdleBytes() == 0 && (pool == null) == (budget == 0), "Unexpected initial snapshot budget.");
        // One MiB of UTF-16 content plus the generated DTO and stream framing.
        var payload = new SnapshotParent
        {
            Text = new string('x', 256 * 1024),
            Child = new() { Text = new string('y', 256 * 1024) }
        };
        var limits = new NodeLimits { MaxPayloadBytes = 2 * 1024 * 1024 };
        var pipe = "n5-dtos-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().UseRuntimeContext(runtime).UseLimits(limits)
            .ListenPipe("api", pipe).AllowAnonymous("api").Build();
        await using var client = SharpLinkNode.CreateBuilder().UseRuntimeContext(runtime).UseLimits(limits)
            .DialPipe("hub", pipe).AllowAnonymous("hub").Build();
        var wave = new SnapshotWave(runtime, payload, IdleBytes);
        await using var forward = await server.CreateServiceAsync<ISnapshotUpload>(wave, Expose.On("api"), ct);
        await using var reverse = await client.CreateServiceAsync<ISnapshotUpload>(wave, Expose.On("hub"), ct);
        runtime.Dispose();
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var clients = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => client.OpenSessionAsync("hub", ct)));
        while (server.Peers.Sessions.Count < 3) await Task.Delay(1, ct);
        var peers = clients.Concat(server.Peers.Sessions).ToArray();
        Check(peers.Length == 6, "Expected three bidirectional sessions.");

        // Activate both pools serially. Concurrent first returns may drop a shell.
        var codec = (IRpcSizedCodec<SnapshotParent>)runtime.Codecs.GetCodec<SnapshotParent>();
        Check(codec.TryGetEncodedSize(payload, out var size, out var seed) && seed != null, "Missing warm-up snapshot.");
        codec.ReleaseSnapshot(seed);
        await RunAsync(wave.Round);
        // Measure one nested shell pair without counting the resident pool arrays.
        var warm = IdleBytes();
        Check(codec.TryGetEncodedSize(payload, out _, out var pair) && pair != null, "Missing nested capture.");
        int pairBytes = warm - IdleBytes();
        codec.ReleaseSnapshot(pair);
        Check((budget == 0 ? pairBytes == 0 : pairBytes > 0) && IdleBytes() == warm,
            "Renting and returning a nested snapshot changed the warmed budget.");

        var measured = new SnapshotRound(IdleBytes);
        wave.Round = measured;
        await RunAsync(measured);
        var idle = IdleBytes();
        Check(measured.IdleAtPeak >= 0 && measured.IdleBefore - measured.IdleAtPeak == 6 * pairBytes &&
            measured.IdleBefore == idle && idle <= budget && (budget == 0 || idle > 0),
            $"Snapshot bytes before/during/after capture: {measured.IdleBefore}/{measured.IdleAtPeak}/{idle}.");

        await client.DisposeAsync().AsTask().WaitAsync(ct);
        Check(budget == 0 || IdleBytes() > 0, "The first node retired the surviving node's snapshot pool.");
        await server.DisposeAsync().AsTask().WaitAsync(ct);
        foreach (var writer in measured.Writers)
            await ExpectAsync<ObjectDisposedException>(() => Task.FromResult(writer.Capacity), _ => true);
        Check(IdleBytes() == 0, "The final node left snapshot storage charged.");
        Console.WriteLine($"RFC502 budget={budget} pairBytes={pairBytes} receiveReserved={measured.Reserved} " +
            $"receiveAfter={measured.ReservedAfter} encoded={measured.Encoded} activeAfter={measured.ActiveBytes} " +
            $"writerCapacity={measured.Capacity} idleBefore={measured.IdleBefore} idleAtPeak={measured.IdleAtPeak} " +
            $"idleAfter={idle} idleAfterDispose={IdleBytes()}");

        async Task RunAsync(SnapshotRound round)
        {
            int started = 0, closed = 0;
            var granted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var calls = peers.Select(peer => peer.GetProxy<ISnapshotUpload>().UploadAsync(Input(), ct).AsTask());
            var sizes = await Task.WhenAll(calls).WaitAsync(ct);
            while (Volatile.Read(ref closed) < 6) await Task.Delay(1, ct);
            round.ReservedAfter = peers.Sum(p => p.ReservedStreamBytes);
            Check(closed == 6 && round.ReservedAfter == 0 && peers.All(p => p.IsActive),
                "Early completion did not drain six producers and their receive reservations.");
            Check(round.Reserved == 6 * limits.MaxPayloadBytes, "Missing first-item receive reservations.");
            Check(sizes.All(n => n == size && n > 1024 * 1024) && round.Encoded == sizes.Sum() &&
                round.Capacity >= round.Encoded && round.ActiveBytes == 0 &&
                round.Writers.Distinct(ReferenceEqualityComparer.Instance).Count() == 6,
                "The six live DTO writers did not drain.");

            async IAsyncEnumerable<SnapshotParent> Input()
            {
                try
                {
                    // MoveNext runs only after credit. Hold every first grant before sending any item.
                    if (Interlocked.Increment(ref started) == 6)
                    {
                        round.Reserved = peers.Sum(peer => peer.ReservedStreamBytes);
                        granted.SetResult();
                    }
                    await granted.Task.WaitAsync(ct);
                    yield return payload;
                    yield return new SnapshotParent { Text = "unused" };
                }
                finally { Interlocked.Increment(ref closed); }
            }
        }
    }

    private sealed class SnapshotRound(Func<int> readIdle)
    {
        private readonly TaskCompletionSource _received = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _arrived;
        internal readonly List<IRpcByteBufferWriter> Writers = [];
        internal int Reserved, ReservedAfter, Encoded, Capacity, ActiveBytes, IdleBefore, IdleAtPeak;

        internal Task WaitForInputsAsync(CancellationToken token)
        {
            // Exclude sender-side captures from the six receiver-side leases.
            if (Interlocked.Increment(ref _arrived) == 6)
            {
                IdleBefore = readIdle();
                _received.SetResult();
            }
            return _received.Task.WaitAsync(token);
        }

        internal Task HoldAsync(IRpcByteBufferWriter writer, CancellationToken token)
        {
            lock (Writers)
            {
                Writers.Add(writer);
                if (Writers.Count == 6)
                {
                    Encoded = Writers.Sum(w => w.WrittenCount);
                    Capacity = Writers.Sum(w => w.Capacity);
                    IdleAtPeak = readIdle();
                    _held.SetResult();
                }
            }
            return _held.Task.WaitAsync(token);
        }
    }
}
