using System.IO.Pipes;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading;

namespace SharpLink.UnitTests.Runtime;

public class SharedMemoryPipelineLifecycleTests
{
    [Test]
    public async Task ReaderCompletionShouldWaitForAPendingReadOperation()
    {
        await using var harness = await PipelineHarness.CreateAsync();
        var reader = new SharedMemoryPipeReader(harness.Direction, harness.Control, spinCount: 0);
        var pendingField = typeof(SharedMemoryPipeReader).GetField(
            "_readOperationPending",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        pendingField.SetValue(reader, 1);

        var completion = reader.CompleteAsync().AsTask();
        var completedBeforeReadExited = completion.IsCompleted;
        if (!completion.IsCompleted)
        {
            pendingField.SetValue(reader, 0);
            var release = (TaskCompletionSource<bool>)typeof(SharedMemoryPipeReader).GetField(
                    "_readActivityReleased",
                    BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(reader)!;
            release.TrySetResult(true);
            await completion.WaitAsync(TimeSpan.FromSeconds(2));
        }

        await Assert.That(completedBeforeReadExited).IsFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ConcurrentCloseMustJoinTheBufferThroughAdvance(bool staged)
    {
        await using var harness = await PipelineHarness.CreateAsync();
        var reader = new SharedMemoryPipeReader(harness.Direction, harness.Control, spinCount: 0);
        var writer = new SharedMemoryPipeWriter(harness.Direction, harness.PeerControl, spinCount: 0);
        var timeout = TimeSpan.FromSeconds(5);
        await WriteByte(21);
        if (staged)
        {
            var prefix = await reader.ReadAsync().AsTask().WaitAsync(timeout);
            reader.AdvanceTo(prefix.Buffer.Start, prefix.Buffer.End);
            await WriteByte(34);
        }
        var result = await reader.ReadAsync().AsTask().WaitAsync(timeout);
        Task first;
        Task second;
        try
        {
            first = reader.CompleteAsync().AsTask();
            second = reader.CompleteAsync().AsTask();
            if (first.IsCompleted || second.IsCompleted || result.Buffer.FirstSpan[0] != 21 ||
                result.Buffer.Length != (staged ? 2 : 1))
                throw new InvalidOperationException("A close crossed the consumer's live buffer.");
            try
            {
                reader.TryRead(out _);
                throw new Exception("A late read claimed a live buffer.");
            }
            catch (InvalidOperationException) { }
            if (first.IsCompleted || second.IsCompleted)
                throw new InvalidOperationException("A rejected read released another consumer's lease.");
        }
        finally
        {
            reader.AdvanceTo(result.Buffer.End);
        }
        await Task.WhenAll(first, second).WaitAsync(timeout);
        if (!reader.TryRead(out var end) || !end.IsCompleted || !end.Buffer.IsEmpty)
            throw new InvalidOperationException("Expected an empty completed read.");
        await writer.CompleteAsync();

        async Task WriteByte(byte value)
        {
            writer.GetSpan(1)[0] = value;
            writer.Advance(1);
            await writer.FlushAsync().AsTask().WaitAsync(timeout);
        }
    }

    [Test]
    public async Task RejectedSecondReadShouldNotBreakTheActiveReadCancellation()
    {
        await using var harness = await PipelineHarness.CreateAsync();
        var reader = new SharedMemoryPipeReader(harness.Direction, harness.Control, spinCount: 0);
        using var cancellation = new CancellationTokenSource();
        var first = reader.ReadAsync(cancellation.Token).AsTask();
        var second = reader.ReadAsync().AsTask();
        await Task.Yield();

        if (second.Exception?.GetBaseException() is not InvalidOperationException)
            throw new Exception("expected the second pending read to be rejected");
        cancellation.Cancel();
        try
        {
            await first.WaitAsync(TimeSpan.FromSeconds(2));
            throw new Exception("expected the active read to observe its cancellation token");
        }
        catch (OperationCanceledException exception) when (exception.CancellationToken == cancellation.Token)
        {
        }

        // Cancellation of the first wait must not poison a reused state machine or pulse.
        var next = reader.ReadAsync();
        await Assert.That(next.IsCompleted).IsFalse();
        reader.CancelPendingRead();
        var canceled = await next.AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        await Assert.That(canceled.IsCanceled && canceled.Buffer.IsEmpty).IsTrue();
        reader.AdvanceTo(canceled.Buffer.End);
        reader.Complete();
    }

    [Test]
    public async Task RejectedSecondReadShouldNotBreakTheActiveReadNotification()
    {
        await using var harness = await PipelineHarness.CreateAsync();
        var reader = new SharedMemoryPipeReader(harness.Direction, harness.Control, spinCount: 0);
        var writer = new SharedMemoryPipeWriter(harness.Direction, harness.PeerControl, spinCount: 0);
        var first = reader.ReadAsync().AsTask();
        await Task.Delay(50);
        var second = reader.ReadAsync().AsTask();
        await Task.Yield();

        if (second.Exception?.GetBaseException() is not InvalidOperationException)
            throw new Exception("expected the second pending read to be rejected");
        writer.GetSpan(1)[0] = 42;
        writer.Advance(1);
        await writer.FlushAsync();

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(2);
        while (!first.IsCompleted && DateTime.UtcNow < deadline)
            await Task.Delay(10);

        var activeReadObservedData = first.IsCompleted;
        reader.CancelPendingRead();
        var result = await first.WaitAsync(TimeSpan.FromSeconds(2));
        if (!result.Buffer.IsEmpty)
            reader.AdvanceTo(result.Buffer.End);

        await Assert.That(activeReadObservedData).IsTrue();
    }

    [Test]
    [Arguments(8)]
    [Arguments(64)]
    public async Task ShortSpinShouldStillArmAndReceiveARegularWrite(int spinCount)
    {
        await using var harness = await PipelineHarness.CreateAsync();
        var reader = new SharedMemoryPipeReader(harness.Direction, harness.Control, spinCount);
        var writer = new SharedMemoryPipeWriter(harness.Direction, harness.PeerControl, spinCount);
        var read = reader.ReadAsync().AsTask();
        await Assert.That(read.IsCompleted).IsFalse();

        writer.GetSpan(1)[0] = 42;
        writer.Advance(1);
        await writer.FlushAsync();

        var result = await read.WaitAsync(TimeSpan.FromSeconds(2));
        await Assert.That(result.Buffer.Length).IsEqualTo(1L);
        await Assert.That(result.Buffer.FirstSpan[0]).IsEqualTo((byte)42);
        reader.AdvanceTo(result.Buffer.End);
        reader.Complete();
        writer.Complete();
    }

    [Test]
    [Arguments(8)]
    [Arguments(64)]
    public async Task ShortSpinShouldStillResumeAWriterAfterSpaceReturns(int spinCount)
    {
        await using var harness = await PipelineHarness.CreateAsync();
        var reader = new SharedMemoryPipeReader(harness.Direction, harness.Control, spinCount);
        var writer = new SharedMemoryPipeWriter(harness.Direction, harness.PeerControl, spinCount);
        var capacity = harness.Direction.Capacity;
        writer.GetSpan(capacity)[..capacity].Clear();
        writer.Advance(capacity);
        await writer.FlushAsync();

        writer.GetSpan(1)[0] = 42;
        writer.Advance(1);
        var flush = writer.FlushAsync().AsTask();
        await Assert.That(flush.IsCompleted).IsFalse();
        await Assert.That(reader.TryRead(out var full)).IsTrue();
        await Assert.That(full.Buffer.Length).IsEqualTo((long)capacity);
        reader.AdvanceTo(full.Buffer.End);

        await flush.WaitAsync(TimeSpan.FromSeconds(2));
        await Assert.That(reader.TryRead(out var next)).IsTrue();
        await Assert.That(next.Buffer.Length).IsEqualTo(1L);
        await Assert.That(next.Buffer.FirstSpan[0]).IsEqualTo((byte)42);
        reader.AdvanceTo(next.Buffer.End);
        reader.Complete();
        writer.Complete();
    }

    [Test]
    public async Task ReaderShouldWaitForNewBytesAfterExaminingTheStagedTail()
    {
        await using var harness = await PipelineHarness.CreateAsync();
        var reader = new SharedMemoryPipeReader(harness.Direction, harness.Control, spinCount: 0);
        var writer = new SharedMemoryPipeWriter(harness.Direction, harness.PeerControl, spinCount: 0);
        var capacity = harness.Direction.Capacity;

        try
        {
            await WriteAsync(capacity, 1);
            var first = await ReadAsync();
            reader.AdvanceTo(first.Buffer.Start, first.Buffer.End);

            await WriteAsync(capacity, 2);
            var firstTwo = await ReadAsync();
            await Assert.That(firstTwo.Buffer.Length).IsEqualTo(2L * capacity);
            reader.AdvanceTo(firstTwo.Buffer.GetPosition(capacity), firstTwo.Buffer.End);

            await WriteAsync(capacity, 3);
            var lastTwo = await ReadAsync();
            await Assert.That(lastTwo.Buffer.Length).IsEqualTo(2L * capacity);
            await Assert.That(lastTwo.Buffer.FirstSpan.Length).IsEqualTo(capacity);
            await Assert.That(lastTwo.Buffer.FirstSpan[0]).IsEqualTo((byte)2);
            // This releases the current first staging segment, whose running index is nonzero.
            reader.AdvanceTo(lastTwo.Buffer.GetPosition(capacity), lastTwo.Buffer.End);

            await Assert.That(reader.TryRead(out _)).IsFalse();
            await WriteAsync(1, 4);
            var tail = await ReadAsync();
            await Assert.That(tail.Buffer.Length).IsEqualTo(capacity + 1L);
            await Assert.That(tail.Buffer.FirstSpan[0]).IsEqualTo((byte)3);
            await Assert.That(tail.Buffer.Slice(capacity).FirstSpan[0]).IsEqualTo((byte)4);
            reader.AdvanceTo(tail.Buffer.End);
        }
        finally
        {
            reader.Complete();
            writer.Complete();
        }

        Task<System.IO.Pipelines.ReadResult> ReadAsync() => reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));

        async Task WriteAsync(int length, byte value)
        {
            writer.GetSpan(length)[..length].Fill(value);
            writer.Advance(length);
            await writer.FlushAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    [Test]
    [Arguments(false, false, false)]
    [Arguments(true, false, false)]
    [Arguments(false, true, false)]
    [Arguments(true, true, false)]
    [Arguments(false, true, true)]
    public async Task StagedReadShouldDrainPublishedBytesBeforeReportingControlFault(
        bool useTryRead, bool publishTail, bool waitBeforeFault)
    {
        await using var harness = await PipelineHarness.CreateAsync();
        var direction = harness.Direction;
        var reader = new SharedMemoryPipeReader(direction, harness.Control, spinCount: 0);
        var timeout = TimeSpan.FromSeconds(5);
        try
        {
            direction.Memory.Span[0] = 1;
            direction.PublishWritePosition(1);
            var prefix = await ReadAsync();
            reader.AdvanceTo(prefix.Buffer.Start, prefix.Buffer.End);

            var pending = waitBeforeFault ? ReadAsync() : null;
            if (publishTail)
            {
                direction.Memory.Span[1] = 2;
                direction.PublishWritePosition(2);
            }

            // Publish without a data pulse so the invalid signal is the only wake.
            await harness.SendUnknownSignalAsync();
            if (pending is null)
                await harness.Control.WaitForDataPulseAsync().AsTask().WaitAsync(timeout);

            if (publishTail)
            {
                var tail = await (pending ?? ReadAsync());
                var bytes = tail.Buffer.ToArray();
                reader.AdvanceTo(tail.Buffer.GetPosition(1));
                await Assert.That(tail.IsCompleted).IsFalse();
                await Assert.That(bytes).IsEquivalentTo(new byte[] { 1, 2 });

                // Leave the final byte unexamined, then examine it without consuming it.
                var remaining = await ReadAsync();
                bytes = remaining.Buffer.ToArray();
                reader.AdvanceTo(remaining.Buffer.Start, remaining.Buffer.End);
                await Assert.That(remaining.IsCompleted).IsFalse();
                await Assert.That(bytes).IsEquivalentTo(new byte[] { 2 });
            }

            try
            {
                var unexpected = await ReadAsync();
                reader.AdvanceTo(unexpected.Buffer.End);
                throw new Exception("The staged reader returned a buffer instead of the control fault.");
            }
            catch (SharpLinkException exception)
            {
                await Assert.That(exception.Code).IsEqualTo(SharpLinkErrorCode.ProtocolViolation);
            }
        }
        finally
        {
            reader.Complete();
        }

        Task<System.IO.Pipelines.ReadResult> ReadAsync()
        {
            if (!useTryRead)
                return reader.ReadAsync().AsTask().WaitAsync(timeout);
            if (!reader.TryRead(out var result))
                throw new Exception("Expected a readable buffer or a control fault.");
            return Task.FromResult(result);
        }
    }

    [Test]
    [NotInParallel]
    [Arguments(true)]
    [Arguments(false)]
    public async Task LateReadDuringCompletionMustNotBorrowAnotherConnectionsStagingHead(bool useAsyncRead)
    {
        const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
        await using var first = await PipelineHarness.CreateAsync();
        await using var second = await PipelineHarness.CreateAsync();
        var firstReader = new SharedMemoryPipeReader(first.Direction, first.Control, spinCount: 0);
        var firstWriter = new SharedMemoryPipeWriter(first.Direction, first.PeerControl, spinCount: 0);
        var secondReader = new SharedMemoryPipeReader(second.Direction, second.Control, spinCount: 0);
        var secondWriter = new SharedMemoryPipeWriter(second.Direction, second.PeerControl, spinCount: 0);

        var staging = typeof(SharedMemoryPipeReader).GetField("_staging", PrivateInstance)!;
        var heads = staging.FieldType.GetField("HeadPool", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        var rent = heads.GetType().GetMethod("TryRent", PrivateInstance)!;
        var @return = heads.GetType().GetMethod("Return", PrivateInstance)!;
        var held = new List<object>();
        // Leave the returned head as the only available shell in this isolated test.
        while (rent.Invoke(heads, null) is { } idle)
            held.Add(idle);

        Task? close = null;
        try
        {
            await WriteAsync(firstWriter, 4096, 0x31);
            var firstPrefix = await firstReader.ReadAsync();
            firstReader.AdvanceTo(firstPrefix.Buffer.Start, firstPrefix.Buffer.End);
            var head = (ReadOnlySequenceSegment<byte>)staging.GetValue(firstReader)!;
            await WriteAsync(firstWriter, 1, 0x42);

            await WriteAsync(secondWriter, 4096, 0x53);
            var secondPrefix = await secondReader.ReadAsync();

            var outboundGate = typeof(SharedMemoryControlChannel).GetField("_outboundStateGate", PrivateInstance)!
                .GetValue(first.Control)!;
            System.IO.Pipelines.ReadResult late = default;
            bool observedLocalEnd;
            object? borrowedHead = null;
            // Make Complete publish local closure, then stop at the real space
            // notification before it can detach staging. A late read must not
            // enter the old staging epoch even while that owner is still attached.
            lock (outboundGate)
            {
                first.Direction.SetWriterWaiting();
                close = Task.Run(() => firstReader.Complete());
                if (!SpinWait.SpinUntil(() => first.Direction.IsReaderClosed, TimeSpan.FromSeconds(5)))
                    throw new TimeoutException("Reader did not publish local closure.");
                if (!ReferenceEquals(staging.GetValue(firstReader), head))
                    throw new InvalidOperationException("Close was not held before the staging detach.");

                bool received;
                if (useAsyncRead)
                {
                    var pending = firstReader.ReadAsync();
                    received = pending.IsCompletedSuccessfully;
                    if (received)
                        late = pending.Result;
                    else
                        firstReader.CancelPendingRead();
                }
                else
                {
                    received = firstReader.TryRead(out late);
                }

                observedLocalEnd = received && late.IsCompleted && !late.IsCanceled && late.Buffer.IsEmpty;
                if (received && !late.Buffer.IsEmpty)
                    firstReader.AdvanceTo(late.Buffer.End);
                if (observedLocalEnd)
                {
                    secondReader.AdvanceTo(secondPrefix.Buffer.Start, secondPrefix.Buffer.End);
                    borrowedHead = staging.GetValue(secondReader);
                }
                else
                {
                    secondReader.AdvanceTo(secondPrefix.Buffer.End);
                }
            }

            await close.WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.That(observedLocalEnd).IsTrue();
            await Assert.That(ReferenceEquals(borrowedHead, head)).IsTrue();
            await Assert.That(firstReader.TryRead(out var afterReuse) &&
                afterReuse.IsCompleted && afterReuse.Buffer.IsEmpty).IsTrue();

            await WriteAsync(secondWriter, 1, 0x64);
            secondWriter.Complete(); // A peer EOF must still expose staged bytes.
            var secondTail = await secondReader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.That(secondTail.IsCompleted && !secondTail.IsCanceled).IsTrue();
            await Assert.That(secondTail.Buffer.Length).IsEqualTo(4097L);
            await Assert.That(secondTail.Buffer.FirstSpan[0]).IsEqualTo((byte)0x53);
            await Assert.That(secondTail.Buffer.Slice(4096).FirstSpan[0]).IsEqualTo((byte)0x64);
            secondReader.AdvanceTo(secondTail.Buffer.End);
        }
        finally
        {
            if (close is not null)
                await close.WaitAsync(TimeSpan.FromSeconds(5));
            firstReader.Complete();
            secondReader.Complete();
            firstWriter.Complete();
            secondWriter.Complete();
            foreach (var idle in held)
                @return.Invoke(heads, [idle]);
        }

        static async Task WriteAsync(System.IO.Pipelines.PipeWriter writer, int size, byte value)
        {
            writer.GetSpan(size)[..size].Fill(value);
            writer.Advance(size);
            await writer.FlushAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Test]
    public async Task WriterCompletionShouldJoinAnActiveFlushBeforeReturning()
    {
        await using var harness = await PipelineHarness.CreateAsync();
        var writer = new SharedMemoryPipeWriter(harness.Direction, harness.Control, spinCount: 0);
        writer.Advance(writer.GetMemory(harness.Direction.Capacity).Length);
        await writer.FlushAsync();
        _ = writer.GetMemory(1);
        writer.Advance(1);

        var flush = writer.FlushAsync().AsTask();
        await Task.Delay(50);
        var completion = writer.CompleteAsync().AsTask();
        await Task.Delay(50);
        var returnedBeforeFlush = completion.IsCompleted && !flush.IsCompleted;

        harness.Direction.PublishReadPosition(harness.Direction.Capacity);
        harness.Control.PulseSpaceWaiter();
        await flush.WaitAsync(TimeSpan.FromSeconds(2));
        await completion.WaitAsync(TimeSpan.FromSeconds(2));

        await Assert.That(returnedBeforeFlush).IsFalse();
    }

    private sealed class PipelineHarness : IAsyncDisposable
    {
        private readonly NamedPipeServerStream _server;
        private readonly NamedPipeClientStream _client;
        private readonly SharedMemoryMapping _mapping;

        private PipelineHarness(
            NamedPipeServerStream server,
            NamedPipeClientStream client,
            SharedMemoryMapping mapping,
            SharedMemoryControlChannel control,
            SharedMemoryControlChannel peerControl,
            SharedMemoryRingDirection direction)
        {
            _server = server;
            _client = client;
            _mapping = mapping;
            Control = control;
            PeerControl = peerControl;
            Direction = direction;
        }

        internal SharedMemoryControlChannel Control { get; }
        internal SharedMemoryControlChannel PeerControl { get; }
        internal SharedMemoryRingDirection Direction { get; }

        internal static async Task<PipelineHarness> CreateAsync()
        {
            var pipeName = $"sp{Guid.NewGuid():N}"[..20];
            var server = new NamedPipeServerStream(
                pipeName,
                PipeDirection.InOut,
                1,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            var client = new NamedPipeClientStream(
                ".",
                pipeName,
                PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            var accept = server.WaitForConnectionAsync();
            await client.ConnectAsync();
            await accept;
            var nonce = RandomNumberGenerator.GetBytes(SharedMemoryLayout.NonceBytes);
            var mapping = SharedMemoryMapping.CreateServer(64 * 1024, nonce, out _);
            var control = new SharedMemoryControlChannel(server);
            var peerControl = new SharedMemoryControlChannel(client);
            var direction = SharedMemoryLayout.GetDirection(mapping, clientToServer: true);
            return new PipelineHarness(server, client, mapping, control, peerControl, direction);
        }

        internal ValueTask SendUnknownSignalAsync() => _client.WriteAsync(new byte[] { 0x7F });

        public async ValueTask DisposeAsync()
        {
            await Control.DisposeAsync();
            await PeerControl.DisposeAsync();
            await _mapping.DisposeAsync();
            await _client.DisposeAsync();
            await _server.DisposeAsync();
        }
    }
}
