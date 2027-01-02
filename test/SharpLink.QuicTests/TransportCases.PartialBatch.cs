using System.Buffers;
using System.IO.Pipelines;
using System.Net.Sockets;
using SharpLink.Runtime;

namespace SharpLink.Transport.Quic.Tests;

internal static partial class TransportCases
{
    private enum Pressure { CancelBatch, DisconnectBatch, DrainBatch, Race }

    // Bound both ends of TCP loopback for the partial-write probes. The
    // regular transport race still exercises the operating system defaults.
    private static SocketTransportOptions? TcpWindow(Pressure pressure) => pressure == Pressure.Race
        ? null : new SocketTransportOptions { SendBufferBytes = 64 * 1024, ReceiveBufferBytes = 64 * 1024 };

    private const int PrefixBytes = 4096;
    private static readonly Lazy<byte[]> Batch = new(() =>
    {
        // Exceed the default 8 MiB shared-memory ring and loopback send windows.
        // A non-repeating payload exposes retries even at aligned offsets.
        var bytes = new byte[PrefixBytes + 16 * 1024 * 1024];
        new Random(524).NextBytes(bytes);
        return bytes;
    });

    private static async Task ReadPartialBatchAsync(ITransportConnection caller, Pressure pressure,
        Func<Task> resume, CancellationToken token)
    {
        var expected = Batch.Value;
        var offset = PrefixBytes + 1;
        // Prove progress into the tail lease of this submission. Even if
        // the entire ring is readable, grant just one byte of tail credit.
        var prefix = await caller.Input.ReadAtLeastAsync(offset, token);
        var consumed = prefix.Buffer.Start;
        try
        {
            if (prefix.IsCanceled || prefix.IsCompleted || prefix.Buffer.Length < offset)
                throw new InvalidDataException("Missing partial batch prefix.");
            VerifyBytes(prefix.Buffer, expected, 0);
            consumed = prefix.Buffer.GetPosition(offset);
        }
        finally { caller.Input.AdvanceTo(consumed); }

        await resume();
        if (pressure == Pressure.DisconnectBatch) return;
        if (pressure == Pressure.DrainBatch)
        {
            // Acknowledge the exact boundary before the next submission so
            // ReadExactlyAsync can reject even one extra byte from either batch.
            await ReadExactlyAsync(caller, expected, token, offset);
            CheckFlush(await caller.Output.WriteAsync(new byte[] { 10 }, token));
            await ReadExactlyAsync(caller, Header, token);
            CheckFlush(await caller.Output.WriteAsync(new byte[] { 11 }, token));
            // Detect any extra bytes published by normal writer disposal.
            await ObserveDisconnectAsync(caller, token);
            return;
        }

        // Cancellation can leave any prefix on the wire. Drain through writer
        // disposal so a retry by ordinary PipeWriter completion is visible too.
        while (true)
        {
            ReadResult read;
            try { read = await caller.Input.ReadAsync(token); }
            catch (Exception error) when (IsDisconnect(error)) { break; }
            try
            {
                offset = VerifyBytes(read.Buffer, expected, offset);
                if (read.IsCanceled) throw new InvalidDataException("Unexpected reader cancellation.");
                if (read.IsCompleted) break;
            }
            finally { caller.Input.AdvanceTo(read.Buffer.End); }
        }
        token.ThrowIfCancellationRequested();
    }

    private static async Task WritePartialBatchAsync(ITransportConnection remote, Pressure pressure,
        Task held, Action resume, CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var first = new SegmentLease(Batch.Value.AsMemory(0, PrefixBytes));
        var last = new SegmentLease(Batch.Value.AsMemory(PrefixBytes));
        var write = SubmitAsync();
        if (await Task.WhenAny(held, write) == write || write.IsCompleted)
        {
            await write;
            throw new InvalidDataException("The batch finished before the reader stalled.");
        }
        await held;
        if (first.Returns != 0 || last.Returns != 0)
            throw new InvalidDataException("A segment was released while the tail was outstanding.");

        if (pressure == Pressure.DrainBatch)
        {
            resume();
            CheckFlush(await write);
            VerifyReturns();
            // Local flush alone does not prove receipt. Reuse the same writer
            // only after the peer has consumed the entire original batch.
            await ReadExactlyAsync(remote, [10], token);
            ReadOnlyMemory<byte>[] next = [Header.AsMemory(0, 1), default, Header.AsMemory(1)];
            CheckFlush(await remote.WriteBatchAsync(next, Header.Length, token));
            await ReadExactlyAsync(remote, [11], token);
            return;
        }

        var cancel = pressure == Pressure.CancelBatch;
        if (cancel) await stop.CancelAsync();
        // Anonymous pipes may use blocking native writes. Let the reader drain
        // that write after cancellation without closing its end of the pipe.
        var drain = cancel && remote is AnonymousPipeTransportConnection;
        if (!cancel || drain) resume();
        FlushResult? flush = null;
        try { flush = await write; }
        catch (OperationCanceledException) when (cancel && stop.IsCancellationRequested) { }
        catch (Exception error) when (IsDisconnect(error)) { }
        token.ThrowIfCancellationRequested();
        if (flush is { } result && (cancel ? !result.IsCanceled : !result.IsCompleted))
            throw new InvalidDataException($"Unexpected batch result for {pressure}.");
        VerifyReturns();
        if (cancel && !drain) resume();

        void VerifyReturns()
        {
            if (first.Returns != 1 || last.Returns != 1)
                throw new InvalidDataException("The completed batch did not release both leases exactly once.");
        }

        async Task<FlushResult> SubmitAsync()
        {
            // The sole caller owns both leases until the same WriteBatchAsync returns.
            using (first)
            using (last)
            {
                ReadOnlyMemory<byte>[] segments;
                if (remote is IVectoredWriteTransport)
                {
                    // QUIC and Windows scatter/gather may accept one entire native
                    // send before the peer stalls. Keep a single transport batch,
                    // but require several native sends from the same tail lease.
                    const int chunk = 16 * 1024;
                    segments = new ReadOnlyMemory<byte>[2 + last.Memory.Length / chunk];
                    segments[0] = first.Memory;
                    for (var i = 2; i < segments.Length; ++i)
                        segments[i] = last.Memory.Slice((i - 2) * chunk, chunk);
                }
                else segments = [first.Memory, default, last.Memory];
                return await remote.WriteBatchAsync(segments, Batch.Value.Length, stop.Token);
            }
        }
    }

    private static int VerifyBytes(ReadOnlySequence<byte> bytes, byte[] expected, int position)
    {
        foreach (var segment in bytes)
        {
            if (segment.Length > expected.Length - position ||
                !segment.Span.SequenceEqual(expected.AsSpan(position, segment.Length)))
                throw new InvalidDataException($"Unexpected, reordered or replayed bytes at offset {position}.");
            position += segment.Length;
        }
        return position;
    }

    private static bool IsDisconnect(Exception error) => error is IOException or SocketException or
        ObjectDisposedException or SharpLinkException { Code: SharpLinkErrorCode.ConnectionClosed };

    private sealed class SegmentLease : IDisposable
    {
        private readonly byte[] _buffer;
        private int _returns;
        internal int Returns => Volatile.Read(ref _returns);
        internal ReadOnlyMemory<byte> Memory { get; }

        internal SegmentLease(ReadOnlyMemory<byte> source)
        {
            _buffer = ArrayPool<byte>.Shared.Rent(source.Length);
            source.CopyTo(_buffer);
            Memory = _buffer.AsMemory(0, source.Length);
        }

        public void Dispose()
        {
            if (Interlocked.Increment(ref _returns) != 1)
                throw new InvalidDataException("Duplicate segment return.");
            // Make late consumption observable before the next renter arrives.
            _buffer.AsSpan(0, Memory.Length).Fill(0xcd);
            ArrayPool<byte>.Shared.Return(_buffer);
        }
    }
}
