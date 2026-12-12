using System.Diagnostics.Metrics;
using System.IO.Pipelines;

namespace SharpLink.IntegrationTests;

public partial class SharedMemoryTransportConnectionIntegrationTests
{
    [Test]
    [NotInParallel]
    public async Task SharedMemoryAccumulatedSpillShouldNotRecopyPendingBytes()
    {
        const int capacity = 64 * 1024;
        int[] chunkSizes = [17, 1024, 70_000];
        var spillCopyBytes = 0L;
        using var meterListener = new MeterListener();
        meterListener.InstrumentPublished = static (instrument, listener) =>
        {
            if (instrument.Meter.Name == "SharpLink" &&
                instrument.Name == "sharplink.shared_memory.spill.copy.bytes")
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        meterListener.SetMeasurementEventCallback<long>((_, measurement, _, _) =>
            Interlocked.Add(ref spillCopyBytes, measurement));
        meterListener.Start();

        var (listener, factory, client, server) = await CreateRawPairAsync();
        await using var listenerScope = listener;
        await using var factoryScope = factory;
        await using var clientScope = client;
        await using var serverScope = server;

        var fullRing = client.Output.GetMemory(capacity);
        fullRing.Span[..capacity].Fill(0x41);
        client.Output.Advance(capacity);
        _ = await client.Output.FlushAsync();

        var written = 0;
        foreach (var chunkSize in chunkSizes)
        {
            var chunk = client.Output.GetMemory(chunkSize);
            for (var index = 0; index < chunkSize; index++)
                chunk.Span[index] = unchecked((byte)((written + index) * 31));
            client.Output.Advance(chunkSize);
            written += chunkSize;
        }
        Ensure(Volatile.Read(ref spillCopyBytes) == 0,
            "shared-memory segmented spill does not recopy pending bytes");

        using var cancellation = new CancellationTokenSource();
        var canceledFlush = client.Output.FlushAsync(cancellation.Token).AsTask();
        var initialRead = await server.Input.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        var initialLength = initialRead.Buffer.Length;
        server.Input.AdvanceTo(initialRead.Buffer.End);
        Ensure(initialLength == capacity, "shared-memory accumulated spill initial ring");

        var firstSpillRead = await server.Input.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        cancellation.Cancel();
        var received = ValidateAndConsumePattern(server.Input, firstSpillRead, 0);
        try
        {
            _ = await canceledFlush.WaitAsync(TimeSpan.FromSeconds(2));
            throw new Exception("expected segmented spill flush cancellation");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }

        var resumedFlush = client.Output.FlushAsync().AsTask();
        while (received < written)
        {
            var read = await server.Input.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
            received += ValidateAndConsumePattern(server.Input, read, received);
        }
        Ensure(received == written, "shared-memory accumulated spill byte count");
        _ = await resumedFlush.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Test]
    public async Task SharedMemorySpillShouldFlushWrittenBytesAfterAnUnusedReservation()
    {
        const int capacity = 64 * 1024;
        var (listener, factory, client, server) = await CreateRawPairAsync();
        await using var listenerScope = listener;
        await using var factoryScope = factory;
        await using var clientScope = client;
        await using var serverScope = server;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        // Keep the ring available for the flush; larger reservations use spill.
        var firstLength = client.Output.GetMemory(capacity + 1).Length;
        client.Output.Advance(0);
        var payload = client.Output.GetMemory(firstLength + 1);
        payload.Span[0] = 0x25;
        payload.Span[1] = 0x37;
        client.Output.Advance(2);
        Ensure(client.Output.UnflushedBytes == 2, "only committed spill bytes are pending");

        var flush = await client.Output.FlushAsync(timeout.Token);
        Ensure(!flush.IsCanceled && !flush.IsCompleted && client.Output.UnflushedBytes == 0,
            "unused reservation does not prevent flush");
        var read = await server.Input.ReadAsync(timeout.Token);
        Ensure(read.Buffer.Length == 2 && read.Buffer.FirstSpan[0] == 0x25 && read.Buffer.FirstSpan[1] == 0x37,
            "only committed spill bytes reach the reader");
        server.Input.AdvanceTo(read.Buffer.End);

        client.Output.GetSpan(1)[0] = 0x49;
        client.Output.Advance(1);
        flush = await client.Output.FlushAsync(timeout.Token);
        Ensure(!flush.IsCanceled && !flush.IsCompleted, "writer remains usable after draining spill");
        read = await server.Input.ReadAsync(timeout.Token);
        Ensure(read.Buffer.Length == 1 && read.Buffer.FirstSpan[0] == 0x49, "subsequent write is delivered");
        server.Input.AdvanceTo(read.Buffer.End);

        // Force a fresh spill generation on the same writer after the direct write.
        client.Output.GetSpan(capacity + 1)[0] = 0x5e;
        client.Output.Advance(1);
        Ensure(client.Output.UnflushedBytes == 1, "previous spill bytes are not carried into the next reservation");
        flush = await client.Output.FlushAsync(timeout.Token);
        Ensure(!flush.IsCanceled && !flush.IsCompleted && client.Output.UnflushedBytes == 0,
            "repeated spill drains completely");
        read = await server.Input.ReadAsync(timeout.Token);
        Ensure(read.Buffer.Length == 1 && read.Buffer.FirstSpan[0] == 0x5e, "only the new spill payload is delivered");
        server.Input.AdvanceTo(read.Buffer.End);
    }

    private static int ValidateAndConsumePattern(PipeReader reader, ReadResult read, int offset)
    {
        var length = checked((int)read.Buffer.Length);
        try
        {
            ValidatePattern(read.Buffer, offset);
        }
        finally
        {
            reader.AdvanceTo(read.Buffer.End);
        }
        return length;
    }
}
