using System.Buffers;

namespace SharpLink.UnitTests.Runtime;

public partial class WindowsNamedPipeWriterTests
{
    [Test]
    [Arguments(false, false, "cancel")]
    [Arguments(false, true, "cancel")]
    [Arguments(true, false, "cancel")]
    [Arguments(true, true, "cancel")]
    [Arguments(false, true, "io")]
    [Arguments(true, false, "disposed")]
    public async Task CanceledPumpWriteMustNotReplayItsPrefixDuringShutdown(bool readFault, bool fallback, string outcome)
    {
        using var output = new PartialPipeWriteStream(outcome);
        var writer = new WindowsNamedPipeWriter(output);
        var (first, second) = HoldFlushSlotsIfNeeded(writer, output, fallback);
        var connection = await CreatePipeTransportAsync(output, writer);
        await using var session = new RpcSession(connection, RpcSessionTestFixture.ClientOptions());
        RpcSessionTestFixture.CompleteHandshake(session);
        var frame = CreateResponse(session);
        var prefix = frame.WrittenMemory[..7].ToArray();
        output.HoldNextWrite = true;
        var sent = session.SendPacketAndFlushAsync(frame).AsTask();
        var timeout = TimeSpan.FromSeconds(5);
        try
        {
            await output.Entered.Task.WaitAsync(timeout);
            if (readFault)
                session.NotifyDisconnected(new IOException("input failed during write"));
            var winner = session.PublishedFailure;
            var disposing = session.DisposeAsync().AsTask();
            await output.Closed.Task.WaitAsync(timeout);
            await Assert.That(disposing.IsCompleted).IsFalse();
            await Assert.That(sent.IsCompleted).IsFalse();
            await Assert.That(session.QueuedSendBytes).IsGreaterThan(0L);
            await Assert.That(writer.RetainedBufferCapacityForTests).IsGreaterThan(0);

            output.Release.TrySetResult();
            await disposing.WaitAsync(timeout);
            await session.DisposeAsync().AsTask().WaitAsync(timeout);
            Exception? failure = null;
            try { await sent.WaitAsync(timeout); }
            catch (SharpLinkException error) { failure = error; }
            await Assert.That(failure is SharpLinkException { Code: SharpLinkErrorCode.ConnectionClosed }).IsTrue();
            await Assert.That(ReferenceEquals(winner, session.PublishedFailure)).IsTrue();
            await Assert.That(winner is not null).IsEqualTo(readFault);
            await Assert.That(output.ToArray().SequenceEqual(prefix)).IsTrue();
            await Assert.That(output.WritesAfterSubmission).IsEqualTo(1);
            await Assert.That(output.DisposeCount).IsEqualTo(1);
            await Assert.That(session.QueuedSendBytes).IsEqualTo(0L);
            await Assert.That(writer.RetainedBufferCapacityForTests).IsEqualTo(0);
        }
        finally
        {
            output.Release.TrySetResult();
            await first;
            await second;
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task PipeCompletionMustJoinThePumpWhileCopyOwnsTheDestination(bool afterSuccessfulCloseRace)
    {
        using var output = new PartialPipeWriteStream("success");
        var writer = new WindowsNamedPipeWriter(output);
        var (first, second) = HoldFlushSlotsIfNeeded(writer, output, fallback: true);
        var connection = await CreatePipeTransportAsync(output, writer);
        await using var session = new RpcSession(connection, RpcSessionTestFixture.ClientOptions());
        RpcSessionTestFixture.CompleteHandshake(session);
        var timeout = TimeSpan.FromSeconds(5);
        var copy = new CopyGateFrame();
        var frame = CreateResponse(session, copy);
        var expected = frame.WrittenSpan.ToArray();
        try
        {
            Task disposing;
            Task copying;
            if (afterSuccessfulCloseRace)
            {
                // A is in the fallback write. Queue B before shutdown seals
                // admission, then let A succeed despite native closure.
                var initial = CreateResponse(session);
                expected = initial.WrittenSpan.ToArray();
                output.HoldNextWrite = true;
                var writing = session.SendPacketAndFlushAsync(initial).AsTask();
                await output.Entered.Task.WaitAsync(timeout);
                copying = session.SendPacketAndFlushAsync(frame).AsTask();
                disposing = session.DisposeAsync().AsTask();
                await output.Closed.Task.WaitAsync(timeout);
                output.Release.TrySetResult();
                await writing.WaitAsync(timeout);
                await copy.Entered.Task.WaitAsync(timeout);
            }
            else
            {
                // No physical write exists yet. A read fault still cannot
                // release the destination held by WritePendingBatch.
                copying = Task.Run(async () => await session.SendPacketAndFlushAsync(frame));
                await copy.Entered.Task.WaitAsync(timeout);
                session.NotifyDisconnected(new IOException("input failed during batch copy"));
                disposing = session.DisposeAsync().AsTask();
            }

            await Assert.That(disposing.IsCompleted).IsFalse();
            var transportDisposal = connection.DisposeAsync().AsTask();
            await Assert.That(transportDisposal.IsCompleted).IsFalse();
            await Assert.That(writer.RetainedBufferCapacityForTests).IsGreaterThan(0);
            await Assert.That(writer.UnflushedBytes).IsEqualTo(0L);
            await Assert.That(output.Closed.Task.IsCompleted).IsEqualTo(afterSuccessfulCloseRace);
            copy.Release.TrySetResult();
            await disposing.WaitAsync(timeout);
            await transportDisposal.WaitAsync(timeout);
            var rejected = false;
            try { await copying.WaitAsync(timeout); }
            catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.ConnectionClosed) { rejected = true; }
            await Assert.That(rejected).IsTrue();
            await Assert.That(output.ToArray().SequenceEqual(expected)).IsTrue();
            await Assert.That(output.DisposeCount).IsEqualTo(1);
            await Assert.That(session.QueuedSendBytes).IsEqualTo(0L);
            await Assert.That(writer.RetainedBufferCapacityForTests).IsEqualTo(0);
        }
        finally
        {
            output.Release.TrySetResult();
            copy.Release.TrySetResult();
            await first;
            await second;
        }
    }

    private sealed class CopyGateFrame : MemoryManager<byte>, IRpcByteBufferWriter
    {
        private readonly PooledByteBufferWriter _inner = new();
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int WrittenCount => _inner.WrittenCount;
        public ReadOnlyMemory<byte> WrittenMemory => CreateMemory(WrittenCount);
        public Span<byte> WrittenSpan => _inner.WrittenSpan;
        public int Capacity => _inner.Capacity;
        public void Clear() => _inner.Clear();
        public void Advance(int count) => _inner.Advance(count);
        Memory<byte> IBufferWriter<byte>.GetMemory(int sizeHint) => _inner.GetMemory(sizeHint);
        Span<byte> IBufferWriter<byte>.GetSpan(int sizeHint) => _inner.GetSpan(sizeHint);

        public override Span<byte> GetSpan()
        {
            // Called by frame.Memory.Span after the writer has lent its span.
            Entered.TrySetResult();
            Release.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            return _inner.WrittenSpan;
        }

        public override MemoryHandle Pin(int elementIndex = 0) => throw new NotSupportedException();
        public override void Unpin() { }
        protected override void Dispose(bool disposing) => _inner.Dispose();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task PriorStoppingWithoutNativeCloseShouldDistinguishCancellationFromWriteFailure(bool canceled)
    {
        using var output = new PartialPipeWriteStream(canceled ? "cancel-before-close" : "io-before-write");
        var writer = new WindowsNamedPipeWriter(output);
        var connection = await CreatePipeTransportAsync(output, writer);
        await using var session = new RpcSession(connection, RpcSessionTestFixture.ClientOptions());
        RpcSessionTestFixture.CompleteHandshake(session);
        var frame = CreateResponse(session);
        var expected = canceled ? frame.WrittenMemory[..7].ToArray() : frame.WrittenMemory.ToArray();
        var timeout = TimeSpan.FromSeconds(5);
        output.HoldNextWrite = true;
        var sent = session.SendPacketAndFlushAsync(frame).AsTask();
        try
        {
            await output.Entered.Task.WaitAsync(timeout);
            session.BeginShutdown();
            await Assert.That(session.LifetimeToken.IsCancellationRequested).IsFalse();
            output.Release.TrySetResult();
            var rejected = false;
            try { await sent.WaitAsync(timeout); }
            catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.ConnectionClosed) { rejected = true; }
            await Assert.That(rejected).IsTrue();
            await Assert.That(output.Closed.Task.IsCompleted).IsFalse();
            await session.DisposeAsync().AsTask().WaitAsync(timeout);
            await Assert.That(session.PublishedFailure is null).IsTrue();
            await Assert.That(output.ToArray().SequenceEqual(expected)).IsTrue();
            await Assert.That(output.WritesAfterSubmission).IsEqualTo(canceled ? 1 : 2);
            await Assert.That(output.DisposeCount).IsEqualTo(1);
        }
        finally
        {
            output.Release.TrySetResult();
        }
    }

    [Test]
    public async Task PumpCancellationBeforeSubmissionMustStillCompleteTheAdvancedTail()
    {
        using var output = new MemoryStream();
        var writer = new WindowsNamedPipeWriter(output);
        var connection = await CreatePipeTransportAsync(output, writer);
        await using var session = new RpcSession(connection, RpcSessionTestFixture.ClientOptions());
        RpcSessionTestFixture.CompleteHandshake(session);
        var frame = CreateResponse(session);
        var expected = frame.WrittenMemory.ToArray();
        var shutdown = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        writer.BeforeSubmitWriteForTests = () =>
        {
            writer.BeforeSubmitWriteForTests = null;
            shutdown.TrySetResult(session.DisposeAsync().AsTask());
        };
        var sent = session.SendPacketAndFlushAsync(frame).AsTask();
        var timeout = TimeSpan.FromSeconds(5);
        var disposing = await shutdown.Task.WaitAsync(timeout);
        await disposing.WaitAsync(timeout);
        Exception? failure = null;
        try { await sent.WaitAsync(timeout); }
        catch (SharpLinkException error) { failure = error; }
        await Assert.That(failure is SharpLinkException { Code: SharpLinkErrorCode.ConnectionClosed }).IsTrue();
        await Assert.That(output.ToArray().SequenceEqual(expected)).IsTrue();
        await Assert.That(session.QueuedSendBytes).IsEqualTo(0L);
    }

    private static IRpcByteBufferWriter CreateResponse(RpcSession session, IRpcByteBufferWriter? destination = null)
    {
        var frame = destination ?? session.RentFrameWriter();
        using (frame.BeginPacketScope(ProtocolV2FrameType.Response, ProtocolV2FrameFlags.None, 1))
        {
            frame.GetSpan(64)[..64].Fill(0x5a);
            frame.Advance(64);
        }
        return frame;
    }

    private static async Task<StreamTransportConnection> CreatePipeTransportAsync(
        Stream stream, WindowsNamedPipeWriter writer)
    {
        // Exercise the built-in transport's real disposal path on every OS,
        // without changing production selection for arbitrary Streams.
        var connection = new StreamTransportConnection(stream);
        await connection.Output.CompleteAsync();
        typeof(StreamTransportConnection).GetField("<Output>k__BackingField",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(connection, writer);
        return connection;
    }

    private sealed class PartialPipeWriteStream(string outcome) : MemoryStream
    {
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool HoldNextWrite;
        internal int WritesAfterSubmission;
        internal int DisposeCount;

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!HoldNextWrite || Interlocked.Increment(ref WritesAfterSubmission) != 1)
            {
                Write(buffer.Span);
                return;
            }

            if (outcome != "io-before-write")
                Write(buffer.Span[..7]);
            Entered.TrySetResult();
            // Native closure and physical completion are separate boundaries.
            // Keep the recording stream writable so any second attempt is visible.
            await Release.Task;
            if (outcome == "cancel-before-close")
                throw new OperationCanceledException("write canceled after prefix");
            if (outcome is "io" or "io-before-write")
                throw new IOException("injected pipe failure");
            if (outcome == "disposed")
                throw new ObjectDisposedException("pipe closed");
            if (outcome == "success")
            {
                Write(buffer.Span[7..]);
                return;
            }
            cancellationToken.ThrowIfCancellationRequested();
        }

        public override ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref DisposeCount);
            Closed.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }
}
