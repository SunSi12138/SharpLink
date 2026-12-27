using System.Diagnostics.Metrics;
using System.Security.Cryptography;

namespace SharpLink.UnitTests.Runtime;

public partial class SharedMemoryControlChannelTests
{
    private static readonly TimeSpan ReentrancyTimeout = TimeSpan.FromSeconds(5);

    [Test]
    [NotInParallel]
    [Arguments("notification.requests", false)]
    [Arguments("notification.requests", true)]
    [Arguments("notification.coalesced", true)]
    [Arguments("notifications", true)]
    [Arguments("waits", true)]
    [Arguments("cursor.refreshes", true)]
    public async Task MeterDisposalShouldJoinThePublishingFlush(string metric, bool spill)
    {
        var baseline = SharedMemoryMapping.ActiveMappingCount;
        var (connection, input, output, control, stream) = CreateMeterConnection();
        var blocked = metric is "waits" or "cursor.refreshes";
        if (blocked)
        {
            connection.Output.GetSpan(output.Capacity)[..output.Capacity].Clear();
            connection.Output.Advance(output.Capacity);
            await connection.Output.FlushAsync();
        }
        else
        {
            output.SetReaderWaiting();
        }

        if (metric == "notification.coalesced")
        {
            // Hold a different write open so the next data request remains pending.
            control.SignalSpaceAvailable();
            await stream.WriteStarted.Task.WaitAsync(ReentrancyTimeout);
            control.SignalDataAvailable();
        }
        else
        {
            stream.ReleaseWriter();
        }

        // Keep the mapping alive even on a broken implementation that skips
        // the direct flush. Observe whether disposal got as far as closing input.
        input.PublishWritePosition(1);
        var read = await connection.Input.ReadAsync();
        connection.Output.GetSpan(spill ? output.Capacity + 1 : 1)[0] = 42;
        connection.Output.Advance(1);

        var disposal = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        var closedInputDuringFlush = false;
        var expectedTag = metric switch
        {
            "waits" => "writer",
            "cursor.refreshes" => "writer_read",
            _ => "data"
        };
        using var listener = ListenOnce(metric, expectedTag, () =>
        {
            // Only start disposal on the observer stack. Join it from outside
            // the callback that the transport itself must finish first.
            var task = connection.DisposeAsync().AsTask();
            closedInputDuringFlush = input.IsReaderClosed;
            disposal.TrySetResult(task);
        });
        var flush = Task.Run(async () => await connection.Output.FlushAsync());
        try
        {
            await flush.WaitAsync(ReentrancyTimeout);
            var close = await disposal.Task.WaitAsync(ReentrancyTimeout);
            await Assert.That(close.IsCompleted).IsFalse();
            // The written notification runs on the control writer and can
            // legitimately arrive after the publisher has left the flush.
            if (metric != "notifications")
                await Assert.That(closedInputDuringFlush).IsFalse();
        }
        finally
        {
            stream.ReleaseWriter();
            connection.Input.AdvanceTo(read.Buffer.End);
        }
        await disposal.Task.Unwrap().WaitAsync(ReentrancyTimeout);
        await Assert.That(connection.Output.UnflushedBytes).IsEqualTo(0L);
        await Assert.That(SharedMemoryMapping.ActiveMappingCount).IsEqualTo(baseline);
    }

    [Test]
    [NotInParallel]
    public async Task CursorDisposalShouldRejectTheReservationBeforeBorrowingMemory()
    {
        var (connection, input, output, _, stream) = CreateMeterConnection();
        stream.ReleaseWriter();
        input.PublishWritePosition(1);
        var read = await connection.Input.ReadAsync();
        Task? disposal = null;
        using var listener = ListenOnce("cursor.refreshes", "writer_read",
            () => disposal = connection.DisposeAsync().AsTask());
        var rejected = false;
        try
        {
            // The oversized hint forces a refresh before renting spill storage.
            _ = connection.Output.GetMemory(output.Capacity + 1);
            connection.Output.Advance(0);
        }
        catch (ObjectDisposedException)
        {
            rejected = true;
        }
        finally
        {
            connection.Input.AdvanceTo(read.Buffer.End);
        }
        await (disposal ?? throw new Exception("Expected a synchronous cursor observation.")).WaitAsync(ReentrancyTimeout);
        await Assert.That(rejected).IsTrue();
    }

    [Test]
    [NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AdvanceObserverShouldSeeTheCommittedReservation(bool spill)
    {
        var (connection, _, output, _, stream) = CreateMeterConnection();
        stream.ReleaseWriter();
        await using var owner = connection;
        Task? completion = null;
        using var listener = ListenOnce(spill ? "spill.bytes" : "direct_write.bytes",
            spill ? "backpressure" : null, () => completion = connection.Output.CompleteAsync().AsTask());
        connection.Output.GetSpan(spill ? output.Capacity + 1 : 1)[0] = 42;
        connection.Output.Advance(1);
        await (completion ?? throw new Exception("Expected a synchronous byte observation.")).WaitAsync(ReentrancyTimeout);
        await Assert.That(output.ReadWritePosition()).IsEqualTo(spill ? 0L : 1L);
        await Assert.That(connection.Output.UnflushedBytes).IsEqualTo(0L);
    }

    [Test]
    [NotInParallel]
    [Arguments("waits")]
    [Arguments("cursor.refreshes")]
    [Arguments("staging.bytes")]
    public async Task ReaderMeterDisposalShouldJoinTheReadOrAdvance(string metric)
    {
        var baseline = SharedMemoryMapping.ActiveMappingCount;
        var (connection, input, _, _, stream) = CreateMeterConnection();
        stream.ReleaseWriter();
        var staging = metric == "staging.bytes";
        if (staging)
            input.PublishWritePosition(1);
        Task? disposal = null;
        var early = false;
        using var listener = ListenOnce(metric, metric switch
        {
            "waits" => "reader",
            "cursor.refreshes" => "reader_write",
            _ => null
        }, () =>
        {
            disposal = connection.DisposeAsync().AsTask();
            early = disposal.IsCompleted;
        });
        var read = await connection.Input.ReadAsync().AsTask().WaitAsync(ReentrancyTimeout);
        if (staging)
            connection.Input.AdvanceTo(read.Buffer.Start, read.Buffer.End);
        else
            await Assert.That(read.IsCompleted && read.Buffer.IsEmpty).IsTrue();
        await (disposal ?? throw new Exception("Expected a synchronous read observation.")).WaitAsync(ReentrancyTimeout);
        await Assert.That(early).IsFalse();
        await Assert.That(SharedMemoryMapping.ActiveMappingCount).IsEqualTo(baseline);
    }

    [Test]
    [NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task StagedReadShouldNotReportEofBeforeTheLastPublication(bool useTryRead)
    {
        var (connection, input, _, _, stream) = CreateMeterConnection();
        stream.ReleaseWriter();
        await using var owner = connection;
        var reader = connection.Input;
        input.Memory.Span[0] = 1;
        input.PublishWritePosition(1);
        var prefix = await reader.ReadAsync().AsTask().WaitAsync(ReentrancyTimeout);
        reader.AdvanceTo(prefix.Buffer.Start, prefix.Buffer.End);

        // The peer fills the ring and waits for space. Publish its final byte
        // and half-close while the reader is still appending the full ring.
        input.Memory.Span.Fill(2);
        input.PublishWritePosition(1L + input.Capacity);
        input.SetWriterWaiting();
        using var listener = ListenOnce("notification.requests", "space", () =>
        {
            input.Memory.Span[1] = 3;
            input.PublishWritePosition(2L + input.Capacity);
            input.CloseWriter();
        });

        System.IO.Pipelines.ReadResult middle;
        if (useTryRead)
        {
            if (!reader.TryRead(out middle))
                throw new Exception("Expected the full ring to be readable.");
        }
        else
        {
            middle = await reader.ReadAsync().AsTask().WaitAsync(ReentrancyTimeout);
        }
        reader.AdvanceTo(middle.Buffer.Start, middle.Buffer.End);
        await Assert.That(input.IsWriterClosed).IsTrue();
        await Assert.That(middle.IsCompleted).IsFalse();

        reader.CancelPendingRead();
        var canceled = await reader.ReadAsync().AsTask().WaitAsync(ReentrancyTimeout);
        reader.AdvanceTo(canceled.Buffer.Start);
        await Assert.That(canceled.IsCanceled && canceled.Buffer.IsEmpty).IsTrue();

        var tail = await reader.ReadAsync().AsTask().WaitAsync(ReentrancyTimeout);
        try
        {
            await Assert.That(tail.IsCompleted).IsTrue();
            await Assert.That(tail.Buffer.Length).IsEqualTo(2L + input.Capacity);
            await Assert.That(tail.Buffer.FirstSpan[0]).IsEqualTo((byte)1);
            await Assert.That(tail.Buffer.Slice(input.Capacity).FirstSpan[0]).IsEqualTo((byte)2);
            await Assert.That(tail.Buffer.Slice(1L + input.Capacity).FirstSpan[0]).IsEqualTo((byte)3);
        }
        finally
        {
            reader.AdvanceTo(tail.Buffer.End);
        }
    }

    [Test]
    [NotInParallel]
    public async Task CloseNotificationShouldRejoinTheOriginalDisposal()
    {
        var (connection, _, output, _, stream) = CreateMeterConnection();
        stream.ReleaseWriter();
        output.SetReaderWaiting();
        Task? nested = null;
        using var listener = ListenOnce("notification.requests", "data",
            () => nested = connection.DisposeAsync().AsTask());
        var disposal = connection.DisposeAsync().AsTask();
        await disposal.WaitAsync(ReentrancyTimeout);
        await Assert.That(ReferenceEquals(nested, disposal)).IsTrue();
    }

    [Test]
    [NotInParallel]
    public async Task ANotificationObserverMustNotBlockPublicationInTheOppositeDirection()
    {
        var stream = new ControlledWriterPipeStream();
        stream.ReleaseWriter();
        await using var control = new SharedMemoryControlChannel(stream);
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var listener = ListenOnce("notification.requests", "space", () =>
        {
            entered.TrySetResult();
            release.Wait(ReentrancyTimeout + ReentrancyTimeout);
        });
        var first = Task.Run(control.SignalSpaceAvailable);
        Task? second = null;
        try
        {
            await entered.Task.WaitAsync(ReentrancyTimeout);
            // A concurrent writer close may already hold the session's disposal
            // lock when it needs to queue the final data notification.
            second = Task.Run(control.SignalDataAvailable);
            await second.WaitAsync(ReentrancyTimeout);
        }
        finally
        {
            release.Set();
            await first.WaitAsync(ReentrancyTimeout);
            if (second is not null)
                await second.WaitAsync(ReentrancyTimeout);
        }
    }

    private static MeterListener ListenOnce(string metric, string? expectedTag, Action callback)
    {
        var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meter) =>
        {
            if (instrument.Meter.Name == "SharpLink" && instrument.Name == $"sharplink.shared_memory.{metric}")
                meter.EnableMeasurementEvents(instrument);
        };
        var observed = 0;
        listener.SetMeasurementEventCallback<long>((_, measurement, tags, _) =>
        {
            if (measurement != 1 || (expectedTag is not null && (tags.Length != 1 || !Equals(tags[0].Value, expectedTag))))
                return;
            if (Interlocked.Exchange(ref observed, 1) != 0)
                return;
            callback();
            throw new InvalidOperationException("A failing observer must not interrupt transport cleanup.");
        });
        listener.Start();
        return listener;
    }

    private static (SharedMemoryTransportConnection Connection, SharedMemoryRingDirection Input,
        SharedMemoryRingDirection Output, SharedMemoryControlChannel Control, ControlledWriterPipeStream Stream)
        CreateMeterConnection()
    {
        var nonce = RandomNumberGenerator.GetBytes(SharedMemoryLayout.NonceBytes);
        var mapping = SharedMemoryMapping.CreateServer(64 * 1024, nonce, out _);
        var stream = new ControlledWriterPipeStream();
        var control = new SharedMemoryControlChannel(stream);
        var connection = SharedMemoryTransportConnection.Create(mapping, control, isClient: true, spinCount: 0);
        return (connection, SharedMemoryLayout.GetDirection(mapping, clientToServer: false),
            SharedMemoryLayout.GetDirection(mapping, clientToServer: true), control, stream);
    }
}
