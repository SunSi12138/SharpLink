namespace SharpLink.UnitTests.Runtime;

public partial class SharedMemoryControlChannelTests
{
    [Test]
    [NotInParallel]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    public async Task ReadFaultShouldJoinThePumpCopyEvenWhenTheSourceThrows(bool spill, bool handshake)
    {
        var baseline = SharedMemoryMapping.ActiveMappingCount;
        var (connection, _, output, _, stream) = CreateMeterConnection();
        stream.ReleaseWriter();
        await using var session = new RpcSession(connection, RpcSessionTestFixture.ClientOptions());
        if (!handshake)
            RpcSessionTestFixture.CompleteHandshake(session);

        var frame = new ThrowingCopyFrame();
        var type = handshake ? ProtocolV2FrameType.HandshakeRequest : ProtocolV2FrameType.Response;
        using (frame.BeginPacketScope(type, ProtocolV2FrameFlags.None, handshake ? 0UL : 1UL))
        {
            var length = spill ? output.Capacity : 1;
            frame.GetSpan(length)[..length].Clear();
            frame.Advance(length);
        }

        var send = Task.Run(async () => await session.SendPacketAndFlushAsync(frame));
        bool writerClosedDuringCopy;
        Task close;
        try
        {
            await frame.CopyStarted.Task.WaitAsync(ReentrancyTimeout);
            session.NotifyDisconnected(new IOException("Input failed during the output copy."));
            // NotifyDisconnected starts transport disposal before the pump exits.
            // A second completion must join the same writer shutdown.
            close = connection.Output.CompleteAsync().AsTask();
            writerClosedDuringCopy = close.IsCompleted;
        }
        finally
        {
            frame.FailCopy.TrySetResult();
        }

        var rejected = false;
        try
        {
            await send.WaitAsync(ReentrancyTimeout);
        }
        catch (SharpLinkException exception) when (exception.Code == SharpLinkErrorCode.ConnectionClosed)
        {
            rejected = true;
        }

        await close.WaitAsync(ReentrancyTimeout);
        await connection.DisposeAsync().AsTask().WaitAsync(ReentrancyTimeout);
        await Assert.That(writerClosedDuringCopy).IsFalse();
        await Assert.That(rejected).IsTrue();
        await Assert.That(session.QueuedSendBytes).IsEqualTo(0L);
        await Assert.That(SharedMemoryMapping.ActiveMappingCount).IsEqualTo(baseline);
    }

    [Test]
    [NotInParallel]
    public async Task ConcurrentReaderCompletionShouldJoinClosePublication()
    {
        var (connection, input, _, _, stream) = CreateMeterConnection();
        await using var owner = connection;
        stream.ReleaseWriter();
        input.SetWriterWaiting();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var listener = ListenOnce("notification.requests", "space", () =>
        {
            entered.TrySetResult();
            release.Task.WaitAsync(ReentrancyTimeout).GetAwaiter().GetResult();
        });

        var first = Task.Run(() => connection.Input.Complete());
        Task second;
        bool premature;
        try
        {
            await entered.Task.WaitAsync(ReentrancyTimeout);
            second = connection.Input.CompleteAsync().AsTask();
            premature = second.IsCompleted;
        }
        finally
        {
            release.TrySetResult();
        }

        await Task.WhenAll(first, second).WaitAsync(ReentrancyTimeout);
        await Assert.That(premature).IsFalse();
    }

    [Test]
    [NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SynchronousCompletionInsideFlushShouldLeaveAJoinableClose(bool spill)
    {
        var (connection, _, output, _, stream) = CreateMeterConnection();
        stream.ReleaseWriter();
        output.SetReaderWaiting();
        connection.Output.GetSpan(spill ? output.Capacity + 1 : 1)[0] = 42;
        connection.Output.Advance(1);
        Task? join = null;
        var joinedEarly = false;
        using var listener = ListenOnce("notification.requests", "data", () =>
        {
            connection.Output.Complete();
            join = connection.Output.CompleteAsync().AsTask();
            joinedEarly = join.IsCompleted;
        });

        await Task.Run(async () => await connection.Output.FlushAsync()).WaitAsync(ReentrancyTimeout);
        await using var owner = connection;
        await (join ?? throw new Exception("Expected a synchronous close request.")).WaitAsync(ReentrancyTimeout);
        await Assert.That(joinedEarly).IsFalse();
        await Assert.That(output.IsWriterClosed).IsTrue();
        await Assert.That(output.ReadWritePosition()).IsEqualTo(1L);
    }

    [Test]
    [NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DisposalShouldNotWaitForAnAbandonedExternalReservation(bool spill)
    {
        var baseline = SharedMemoryMapping.ActiveMappingCount;
        var (connection, _, output, _, stream) = CreateMeterConnection();
        stream.ReleaseWriter();
        _ = connection.Output.GetMemory(spill ? output.Capacity + 1 : 1);
        await connection.DisposeAsync().AsTask().WaitAsync(ReentrancyTimeout);
        await Assert.That(SharedMemoryMapping.ActiveMappingCount).IsEqualTo(baseline);
    }

    [Test]
    [NotInParallel]
    public async Task DirectCompletionObserverShouldJoinTheWriterBeforeDisposingInput()
    {
        var (connection, input, output, _, stream) = CreateMeterConnection();
        stream.ReleaseWriter();
        input.PublishWritePosition(1);
        var read = await connection.Input.ReadAsync();
        connection.Output.GetSpan(1)[0] = 42;
        connection.Output.Advance(1);
        output.SetReaderWaiting();
        Task? disposal = null;
        var premature = false;
        using var listener = ListenOnce("notification.requests", "data", () =>
        {
            disposal = connection.DisposeAsync().AsTask();
            premature = input.IsReaderClosed;
        });
        try
        {
            await connection.Output.CompleteAsync().AsTask().WaitAsync(ReentrancyTimeout);
            await Assert.That(output.ReadWritePosition()).IsEqualTo(1L);
        }
        finally
        {
            connection.Input.AdvanceTo(read.Buffer.End);
        }

        await (disposal ?? throw new Exception("Expected a direct publication callback.")).WaitAsync(ReentrancyTimeout);
        await Assert.That(premature).IsFalse();
    }

    private sealed class ThrowingCopyFrame : MemoryManager<byte>, IRpcByteBufferWriter
    {
        private readonly PooledByteBufferWriter _inner = new();
        internal TaskCompletionSource CopyStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource FailCopy { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int WrittenCount => _inner.WrittenCount;
        public ReadOnlyMemory<byte> WrittenMemory => CreateMemory(WrittenCount);
        public Span<byte> WrittenSpan => _inner.WrittenSpan;
        public int Capacity => _inner.Capacity;
        public void Clear() => _inner.Clear();
        public void Advance(int count) => _inner.Advance(count);
        public Span<byte> GetSpan(int sizeHint) => _inner.GetSpan(sizeHint);
        Memory<byte> IBufferWriter<byte>.GetMemory(int sizeHint) => _inner.GetMemory(sizeHint);

        public override Span<byte> GetSpan()
        {
            // The pump reads frame.Memory.Span after borrowing its destination.
            // Always fail here so even the regression cannot touch a freed span.
            CopyStarted.TrySetResult();
            FailCopy.Task.WaitAsync(ReentrancyTimeout).GetAwaiter().GetResult();
            throw new IOException("Injected failure before copying into the destination.");
        }

        public override MemoryHandle Pin(int elementIndex = 0) => throw new NotSupportedException();
        public override void Unpin() { }
        protected override void Dispose(bool disposing) => _inner.Dispose();
    }
}
