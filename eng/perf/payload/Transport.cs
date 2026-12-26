using System.Buffers;
using SharpLink.Abstractions;
using SharpLink.Runtime;

namespace SharpLink.PayloadBenchmarks;

internal static class Transport
{
    internal static async Task MeasureAsync(Measurement run, string transport, byte[] bytes)
    {
        var name = $"payload-{Guid.NewGuid():N}";
        var shm = new SharedMemoryTransportOptions
        {
            CapacityPerDirectionBytes = transport == "sharedmemory-64k" ? 64 * 1024 : 8 * 1024 * 1024
        };
        await using IServerTransportListener listener = transport == "namedpipe"
            ? new NamedPipeServerTransportListener(name)
            : new SharedMemoryServerTransportListener(name, shm);
        await using IClientTransportFactory factory = transport == "namedpipe"
            ? new NamedPipeClientTransportFactory(name)
            : new SharedMemoryClientTransportFactory(name, shm);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        var accept = listener.AcceptAsync(token);
        await using var client = await factory.ConnectAsync(token);
        await using var server = await accept;
        var reader = server.Input;
        var writer = client.Output;
        int partialReads = 0;
        await run.MeasureAsync(TransferAsync, ValidateAndRelease, CheckReads);

        async ValueTask<ReadOnlySequence<byte>> TransferAsync()
        {
            // Request one contiguous reservation. A payload larger than the ring
            // forces a writer spill. A flush can require the reader to free space.
            bytes.AsSpan().CopyTo(writer.GetSpan(bytes.Length));
            writer.Advance(bytes.Length);
            var pending = writer.FlushAsync(token);
            while (true)
            {
                var result = await reader.ReadAsync(token);
                var buffer = result.Buffer;
                if (result.IsCanceled || result.IsCompleted || buffer.Length > bytes.Length)
                {
                    reader.AdvanceTo(buffer.End);
                    throw new IOException("Unexpected transport read.");
                }
                if (buffer.Length == bytes.Length)
                {
                    try
                    {
                        var flush = await pending;
                        if (flush.IsCanceled || flush.IsCompleted)
                            throw new IOException("Transport closed during flush.");
                        return buffer;
                    }
                    catch
                    {
                        reader.AdvanceTo(buffer.End);
                        throw;
                    }
                }
                // Emulate a parser waiting for a full frame, including shared-memory staging.
                partialReads++;
                reader.AdvanceTo(buffer.Start, buffer.End);
            }
        }

        bool ValidateAndRelease(ReadOnlySequence<byte> buffer)
        {
            try
            {
                int offset = 0;
                foreach (var segment in buffer)
                {
                    if (!segment.Span.SequenceEqual(bytes.AsSpan(offset, segment.Length)))
                        return false;
                    offset += segment.Length;
                }
                return offset == bytes.Length;
            }
            finally
            {
                reader.AdvanceTo(buffer.End);
            }
        }

        object CheckReads(int count)
        {
            if (transport == "sharedmemory-64k" && bytes.Length > 64 * 1024 && partialReads < count)
                throw new InvalidDataException("Did not observe the expected incomplete frames.");
            int observed = partialReads;
            partialReads = 0;
            return new { partialReads = observed };
        }
    }
}
