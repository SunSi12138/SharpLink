using System.IO.Pipelines;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ConflictingNodeResourcesNeverAcquireSharedLeases(bool sharedFirst)
    {
        var clock = new ManualTimeProvider();
        using var runtime = new SharpLinkRuntimeContextBuilder().UseTimeProvider(clock)
            .ConfigureBufferPool(o => o.InitialCapacity = 2048).Build();
        await using var survivor = SharpLinkNode.CreateBuilder().UseRuntimeContext(runtime).Build();
        foreach (var setClock in new[] { false, true })
        {
            var builder = SharpLinkNode.CreateBuilder();
            if (sharedFirst) builder.UseRuntimeContext(runtime);
            if (setClock) builder.ConfigureRuntime(o => o.UseTimeProvider(clock));
            else builder.ConfigureRuntime(o => o.ConfigureBufferPool(pool => pool.InitialCapacity = 2048));
            if (!sharedFirst) builder.UseRuntimeContext(runtime);
            await ExpectAsync<InvalidOperationException>(() => Task.FromResult(builder.Build()),
                error => error is not ObjectDisposedException);
            Check(EndpointLeases(runtime) == 1, "A failed Build changed the surviving node's ownership.");
        }

        runtime.Dispose();
        var late = SharpLinkNode.CreateBuilder().UseRuntimeContext(runtime);
        await ExpectAsync<ObjectDisposedException>(() => Task.FromResult(late.Build()), _ => true);
        var buffers = survivor.RuntimeContext.Buffers;
        var writer = buffers.Rent();
        buffers.Return(writer);
        Check(EndpointLeases(runtime) == 1 && ReferenceEquals(clock, survivor.Clock) &&
            ReferenceEquals(buffers, runtime.Buffers) && buffers.InitialCapacity == 2048 &&
            buffers.CountRetainedCopiesForTests(writer) == 1, "The existing node lost its clock or writer pool.");
        await survivor.DisposeAsync();
        Check(EndpointLeases(runtime) == 0 && buffers.RetainedCountForTests == 0, "The last lease failed to drain.");
    }

    // Track the real pipe pools separately. The underlying ledger also checks
    // every individual return, including duplicate returns that totals can hide.
    private sealed class SessionSegments(string name) : MemoryPool<byte>
    {
        private readonly SegmentLedger _ledger = new();
        private int _rents, _returns;

        private sealed class Owner(SessionSegments pool, IMemoryOwner<byte> segment) : IMemoryOwner<byte>
        {
            public Memory<byte> Memory => segment.Memory;
            public void Dispose()
            {
                segment.Dispose();
                Interlocked.Increment(ref pool._returns);
            }
        }

        public override int MaxBufferSize => _ledger.MaxBufferSize;
        public override IMemoryOwner<byte> Rent(int minBufferSize = -1)
        {
            var lease = new Owner(this, _ledger.Rent(minBufferSize));
            Interlocked.Increment(ref _rents);
            return lease;
        }

        internal void Verify(int budget)
        {
            _ledger.Verify();
            Check(_rents == _returns, $"Outstanding segments on {name}: {_rents - _returns}.");
            Console.WriteLine($"RFC502 budget={budget} endpoint={name} segmentRents={_rents} segmentReturns={_returns}");
        }

        protected override void Dispose(bool disposing) { if (disposing) _ledger.Dispose(); }
    }

    // Stage the actual direct tail from PeerWriter. The first flush exposes only
    // the response header and status, after its caller has already timed out.
    private sealed class DelayedReply(PipeWriter output) : PipeWriter
    {
        internal readonly TaskCompletionSource<ReadOnlyMemory<byte>> Submitted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Publish = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Reading = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Deliver = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override void Advance(int bytes) => output.Advance(bytes);
        public override Memory<byte> GetMemory(int sizeHint = 0) => output.GetMemory(sizeHint);
        public override Span<byte> GetSpan(int sizeHint = 0) => output.GetSpan(sizeHint);
        public override void CancelPendingFlush() => output.CancelPendingFlush();
        public override void Complete(Exception? exception = null) => output.Complete(exception);
        public override ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default) => output.FlushAsync(cancellationToken);

        public override async ValueTask<FlushResult> WriteAsync(ReadOnlyMemory<byte> source, CancellationToken cancellationToken = default)
        {
            if (source.Length >= PeerPayload.Threshold && Submitted.TrySetResult(source))
            {
                await Publish.Task.WaitAsync(cancellationToken);
                // pauseWriterThreshold=1 forces the reader to consume the status
                // into a context-owned read lease before this flush can finish.
                var result = await output.FlushAsync(cancellationToken);
                if (result.IsCanceled || result.IsCompleted) return result;
                Reading.SetResult();
                await Deliver.Task.WaitAsync(cancellationToken);
            }
            return await output.WriteAsync(source, cancellationToken);
        }
    }

    private sealed class DelayedEnd(DrainPipe end, DelayedReply replies) : ITransportConnection
    {
        public string Id => end.Id;
        public EndPoint? LocalEndPoint => null;
        public EndPoint? RemoteEndPoint => null;
        public PipeReader Input => end.Input;
        public PipeWriter Output => replies;
        public ValueTask DisposeAsync() => end.DisposeAsync();
    }

    [Test]
    [Arguments(0)]
    [Arguments(1024 * 1024)]
    public async Task SharedLateReplySurvivesRejectedHandshakeAndReverseStreamExit(int budget)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var clock = new ManualTimeProvider();
        using var runtime = new SharpLinkRuntimeContextBuilder().UseTimeProvider(clock)
            .Configure(o => o.MaxPooledDtoSnapshotBytes = budget).Build();
        using var pool = ((IRpcSnapshotPoolProvider)runtime.Codecs).SnapshotPools?.CreateSibling();
        int Idle() => budget - (pool?.Remaining ?? 0);
        using var lateSegments = new SessionSegments("late");
        using var earlySegments = new SessionSegments("early");
        using var siblingSegments = new SessionSegments("sibling");
        using var rejectedSegments = new SessionSegments("reject");
        var limits = new NodeLimits { CallTimeout = TimeSpan.FromSeconds(2) };
        var listen = SharpLinkNode.CreateBuilder().UseRuntimeContext(runtime).UseLimits(limits)
            .AllowAnonymous("late", "early", "sibling")
            .Authenticate("reject", SharpLinkAuthenticator.CreateServer((_, _) =>
                ValueTask.FromResult(SharpLinkAuthenticationResult.Reject())));
        var dial = SharpLinkNode.CreateBuilder().UseRuntimeContext(runtime).UseLimits(limits)
            .AllowAnonymous("late", "early", "sibling", "reject");
        var gate = Connect("late", lateSegments);
        Connect("early", earlySegments);
        Connect("sibling", siblingSegments);
        Connect("reject", rejectedSegments);
        await using var server = listen.Build();
        await using var client = dial.Build();
        var reverse = new Counter(20);
        await using var callback = await client.CreateServiceAsync<INodeV5Counter>(reverse, Expose.On("early"), ct);
        await using var echo = await server.CreateServiceAsync<ICompressionService>(new CompressionService(), Expose.On("late"), ct);
        await using var sibling = await server.CreateServiceAsync<INodeV5Counter>(new Counter(10), Expose.On("sibling"), ct);
        runtime.Dispose();
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var late = await client.OpenSessionAsync("late", ct);
        var early = await client.OpenSessionAsync("early", ct);
        var healthy = await client.OpenSessionAsync("sibling", ct);
        while (server.Peers.Sessions.Count < 3) await Task.Delay(1, ct);
        var back = server.Peers.Sessions.Single(p => p.EndpointName == "early");
        var sender = server.Peers.Sessions.Single(p => p.EndpointName == "late");
        var peers = server.Peers.Sessions.Concat([late, early, healthy]).ToArray();

        var buffers = runtime.Buffers;
        var writers = Enumerable.Range(0, 8).Select(_ => buffers.Rent()).ToArray();
        foreach (var writer in writers) buffers.Return(writer);
        var codec = (IRpcSizedCodec<SnapshotParent>)runtime.Codecs.GetCodec<SnapshotParent>();
        var dto = new SnapshotParent { Text = new string('x', PeerPayload.Threshold), Child = new() { Text = "child" } };
        Check(codec.TryGetEncodedSize(dto, out int size, out var seed) && seed != null, "Missing warm-up capture.");
        codec.ReleaseSnapshot(seed);
        int warm = Idle();
        Check(warm <= budget && (budget == 0 ? pool == null : warm > 0), "Unexpected idle snapshot budget.");
        Check(codec.TryGetEncodedSize(dto, out _, out var capture) && capture != null, "Missing nested capture.");
        try
        {
            var held = Idle();
            var encoded = buffers.Rent();
            byte[] payload;
            try
            {
                codec.SerializeSized(dto, encoded, size, capture);
                Check(encoded.WrittenCount == size, "The encoded size disagrees with the held snapshot.");
                payload = encoded.WrittenMemory.ToArray();
            }
            finally { buffers.Return(encoded); }
            var proxy = late.GetProxy<ICompressionService>();
            var call = proxy.EchoBytesAsync(payload).AsTask();
            var submitted = await gate.Submitted.Task.WaitAsync(ct);
            clock.Advance(limits.CallTimeout);
            await ExpectAsync<SharpLinkException>(() => call.WaitAsync(ct), e => e.Code == SharpLinkErrorCode.DeadlineExceeded);
            while (Buffered(sender) != 0 || buffers.RetainedCountForTests != writers.Length - 1) await Task.Delay(1, ct);
            var sending = writers.Single(w => buffers.CountRetainedCopiesForTests(w) == 0);
            Check(sending.WrittenMemory.Equals(submitted) && submitted.Span[4..].SequenceEqual(payload),
                "The timed-out response no longer owns the submitted DTO bytes.");
            gate.Publish.SetResult();
            await gate.Reading.Task.WaitAsync(ct);
            var reading = writers.Single(w => !ReferenceEquals(w, sending) && buffers.CountRetainedCopiesForTests(w) == 0);
            CheckHeld();

            // Pause a reverse stream with an open receive window, then reject
            // another handshake while the old response has two physical owners.
            var counter = back.GetProxy<INodeV5Counter>();
            await using (var items = counter.Count(100, ct).GetAsyncEnumerator(ct))
            {
                Check(await items.MoveNextAsync() && items.Current == 20 && await items.MoveNextAsync() && items.Current == 21,
                    "Missing reverse stream items.");
                while (Volatile.Read(ref reverse.Produced) < PeerFrame.MaxStreamCredit + 1) await Task.Delay(1, ct);
                var reserved = back.ReservedStreamBytes;
                Check(reserved > 0 && client.AdmissionSnapshot.Active == 1, "Expected a paused stream.");
                await ExpectAsync<SharpLinkException>(() => client.OpenSessionAsync("reject", ct),
                    e => e.Code == SharpLinkErrorCode.AuthenticationRejected);
                Check(back.ReservedStreamBytes == reserved && client.AdmissionSnapshot.Active == 1 &&
                    await healthy.GetProxy<INodeV5Counter>().Add(32, ct) == 42,
                    "Handshake rejection stole an unrelated receive window or route.");
            }
            while (client.AdmissionSnapshot.Active != 0 || server.AdmissionSnapshot.Active != 0 ||
                peers.Any(p => p != sender && HasCalls(p))) await Task.Delay(1, ct);
            Check(reverse.Produced == PeerFrame.MaxStreamCredit + 1 &&
                peers.All(p => p.IsActive && p.ReservedStreamBytes == 0 && Buffered(p) == 0) &&
                EndpointLeases(runtime) == 2 && server.RegisteredSessionCount == 3 && client.RegisteredSessionCount == 3,
                "Early stream disposal leaked capacity or retired another session.");
            CheckHeld();
            Console.WriteLine($"RFC502 budget={budget} encoded={size} idleWarm={warm} idleHeld={held} " +
                $"activeWriters={writers.Length - buffers.RetainedCountForTests} lateSendBytes={Writer(sender).ResidentBytes}");
            gate.Deliver.SetResult();
            // An ordered following response proves the reader dispatched the stale frame.
            byte[] next = [1, 2, 3];
            Check((await proxy.EchoBytesAsync(next).AsTask().WaitAsync(ct)).SequenceEqual(next) &&
                await counter.Add(22, ct) == 42, "A stale response crossed calls or damaged the reverse route.");

            void CheckHeld()
            {
                Check(buffers.RetainedCountForTests == writers.Length - 2 &&
                    buffers.CountRetainedCopiesForTests(sending) == 0 && buffers.CountRetainedCopiesForTests(reading) == 0 &&
                    reading.WrittenCount == 0 && sending.WrittenMemory.Equals(submitted) &&
                    Writer(sender).ResidentBytes == 16 + 8 + submitted.Length &&
                    submitted.Span[4..].SequenceEqual(payload) && Idle() == held && (budget == 0 ? held == 0 : held < warm),
                    "A sibling reclaimed the partial read, physical response or nested capture.");
            }
        }
        finally
        {
            gate.Publish.TrySetResult();
            gate.Deliver.TrySetResult();
            codec.ReleaseSnapshot(capture);
        }
        while (peers.Any(p => HasCalls(p) || Writer(p).ResidentBytes != 0)) await Task.Delay(1, ct);
        Check(Idle() == warm && buffers.RetainedCountForTests == writers.Length &&
            writers.All(w => buffers.CountRetainedCopiesForTests(w) == 1),
            "The last flush failed to restore the exact idle owners.");
        await client.DisposeAsync().AsTask().WaitAsync(ct);
        Check(EndpointLeases(runtime) == 1 && Idle() == warm, "One node drained the other node's shared context.");
        await server.DisposeAsync().AsTask().WaitAsync(ct);
        foreach (var segments in new[] { lateSegments, earlySegments, siblingSegments, rejectedSegments })
            segments.Verify(budget);
        Check(EndpointLeases(runtime) == 0 && Idle() == 0 && buffers.RetainedCountForTests == 0,
            "The last owner left shared resources charged.");

        DelayedReply Connect(string name, SessionSegments segments)
        {
            var input = new Pipe(new PipeOptions(segments));
            var output = new Pipe(new PipeOptions(segments, pauseWriterThreshold: 1, resumeWriterThreshold: 1));
            var replies = new DelayedReply(output.Writer);
            var end = new DrainPipe(input, output);
            var listener = new SingleConnectionListener(name == "late" ? new DelayedEnd(end, replies) : end);
            listen.Listen(name, _ => ValueTask.FromResult<IServerTransportListener>(listener));
            dial.Dial(name, () => new SingleConnectionClientFactory(new DrainPipe(output, input)));
            return replies;
        }

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_buffered")]
        static extern ref long Buffered(PeerSession peer);
        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_writer")]
        static extern ref PeerWriter Writer(PeerSession peer);
        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "HasCalls")]
        static extern bool HasCalls(PeerSession peer);
    }
}
