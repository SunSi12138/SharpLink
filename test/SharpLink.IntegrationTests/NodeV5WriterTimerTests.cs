namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    private sealed class FailingSendClock(bool failCreation = false) : TimeProvider, ITimer
    {
        internal readonly InvalidOperationException Failure = new("Cannot arm the send timeout.");

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            => failCreation ? throw Failure : this;

        public bool Change(TimeSpan dueTime, TimeSpan period)
            => dueTime == Timeout.InfiniteTimeSpan ? true : throw Failure;

        internal Action? Disposing { get; set; }
        public void Dispose() => Disposing?.Invoke();
        public ValueTask DisposeAsync() => default;
    }

    private sealed class HeldReplyStream(bool failCancellation) : MemoryStream
    {
        internal readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal ReadOnlyMemory<byte> Tail { get; private set; }
        internal CancellationToken Token { get; private set; }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.Length < PeerPayload.Threshold) return; // Let the frame prefix through.
            Tail = buffer;
            Token = cancellationToken;
            using var registration = failCancellation
                ? cancellationToken.Register(static () => throw new IOException("Cancellation callback failed."))
                : default;
            // Cancellation alone does not end the stream's use of this memory.
            await Resume.Task;
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    [Test]
    public async Task WriterRejectsPrequeuedFramesWhenCreatingSendTimerFails()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var clock = new FailingSendClock(failCreation: true);
        var stream = new MemoryStream();
        await using var transport = new StreamTransportConnection(stream);
        var writer = new PeerWriter(transport.Output, new(), PeerPayload.Threshold + 8, clock);
        var pool = new CountingPayloadPool();
        var buffer = pool.Rent(PeerPayload.Threshold);
        buffer.GetSpan(PeerPayload.Threshold)[..PeerPayload.Threshold].Fill(42);
        buffer.Advance(PeerPayload.Threshold);
        Task reply;
        using (var owner = new PeerPayload(pool, buffer))
            reply = writer.Send(new(PeerOp.Response, 0, 1, new byte[8], owner));
        var control = writer.Send(new(PeerOp.Pong, 0, 2, []));
        Check(!reply.IsCompleted && !control.IsCompleted && pool.Returns == 0 &&
            writer.ResidentBytes == PeerPayload.Threshold + 40, "Frames were not retained before startup.");

        await ExpectAsync<InvalidOperationException>(() => writer.RunAsync(guard.Token).WaitAsync(guard.Token),
            e => ReferenceEquals(e, clock.Failure));
        Check(reply.IsCompleted && control.IsCompleted, "Pump startup failure left outstanding receipts.");
        await ExpectAsync<RpcDeliveryException>(() => reply, e => !e.OutcomeUnknown);
        await ExpectAsync<RpcDeliveryException>(() => control, e => !e.OutcomeUnknown);
        await ExpectAsync<SharpLinkException>(() => writer.Send(new(PeerOp.Pong, 0, 3, [])),
            e => e.Code == SharpLinkErrorCode.Unavailable);
        Check(pool.Returns == 1 && writer.ResidentBytes == 0 && stream.Length == 0,
            "Pump startup failure leaked a lease, retained bytes or wrote a frame.");
    }

    [Test]
    public async Task WriterSettlesReceiptsBeforeDisposingTheProgressTimer()
    {
        var clock = new FailingSendClock();
        await using var transport = new StreamTransportConnection(new MemoryStream());
        var writer = new PeerWriter(transport.Output, new(), PeerPayload.Threshold, clock);
        var receipt = writer.Send(new(PeerOp.Pong, 0, 1, []));
        var disposed = 0;
        var settled = false;
        clock.Disposing = () =>
        {
            ++disposed;
            settled = receipt.IsCompleted && writer.ResidentBytes == 0;
        };

        var cancelled = new CancellationToken(true);
        await ExpectAsync<OperationCanceledException>(() => writer.RunAsync(cancelled), e => e.CancellationToken == cancelled);
        await ExpectAsync<RpcDeliveryException>(() => receipt, e => !e.OutcomeUnknown);
        Check(disposed == 1 && settled, "Timer disposal could block waiting for its own writer's outstanding receipt.");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task WriterJoinsPendingReplyWhenArmingSendTimeoutFails(bool failCancellation)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var clock = new FailingSendClock();
        var stream = new HeldReplyStream(failCancellation);
        await using var transport = new StreamTransportConnection(stream);
        var writer = new PeerWriter(transport.Output, new(), PeerPayload.Threshold + 8, clock);
        var pool = new CountingPayloadPool();
        var buffer = pool.Rent(PeerPayload.Threshold);
        buffer.GetSpan(PeerPayload.Threshold)[..PeerPayload.Threshold].Fill(42);
        buffer.Advance(PeerPayload.Threshold);
        var tail = buffer.WrittenMemory;
        Task submitted;
        using (var owner = new PeerPayload(pool, buffer))
            submitted = writer.Send(new(PeerOp.Response, 0, 1, new byte[8], owner));
        var queued = writer.Send(new(PeerOp.Response, 0, 2, new byte[8]));

        // Prequeue both replies so the pump runs synchronously up to the held write.
        var pump = writer.RunAsync(guard.Token);
        // Snapshot the held state, then settle every receipt before asserting
        // so a premature failure cannot leave unobserved tasks behind.
        var received = stream.Tail.Equals(tail);
        var retained = !pump.IsCompleted && !submitted.IsCompleted && !queued.IsCompleted &&
            pool.Returns == 0 && writer.ResidentBytes == tail.Length + 48;
        var cancelled = stream.Token.IsCancellationRequested;
        stream.Resume.TrySetResult();

        await ExpectAsync<InvalidOperationException>(() => pump.WaitAsync(guard.Token), e => ReferenceEquals(e, clock.Failure));
        await ExpectAsync<RpcDeliveryException>(() => submitted.WaitAsync(guard.Token),
            e => e.OutcomeUnknown && ReferenceEquals(e.InnerException, clock.Failure));
        await ExpectAsync<RpcDeliveryException>(() => queued.WaitAsync(guard.Token), e => !e.OutcomeUnknown);
        Check(received, "The stream never received the retained reply buffer.");
        Check(retained, "The timer failure released a reply before its physical write settled.");
        Check(cancelled, "The pending write was not asked to stop.");
        Check(pool.Returns == 1 && writer.ResidentBytes == 0, "Writer teardown leaked a buffer or a byte reservation.");
    }
}
