namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    private sealed class FailingSendClock : TimeProvider, ITimer
    {
        internal readonly InvalidOperationException Failure = new("Cannot arm the send timeout.");

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            => this;

        public bool Change(TimeSpan dueTime, TimeSpan period)
            => dueTime == Timeout.InfiniteTimeSpan ? true : throw Failure;

        public void Dispose() { }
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
