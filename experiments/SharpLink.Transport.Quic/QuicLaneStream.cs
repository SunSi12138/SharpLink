using System.Buffers.Binary;
using System.IO.Pipelines;

namespace SharpLink.Transport.Quic;

// One serialized producer and one reader, just like the session send pump and parser.
// QUIC orders each lane. This envelope orders *submissions* across the four lanes in
// each direction, without decoding, copying or independently scheduling RPC frames.
internal sealed class QuicLaneStream(QuicStream[] lanes) : Stream
{
    private static readonly TimeSpan ProgressTimeout = TimeSpan.FromSeconds(10);
    internal const int LaneCount = 4;
    internal const int HeaderBytes = sizeof(long) + sizeof(int);
    internal const int MaxBatchBytes = 128 * 1024 * 1024;

    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _sender = new(1, 1);
    private readonly byte[] _prefix = new byte[HeaderBytes];
    private readonly Task<Header>?[] _pending = new Task<Header>?[LaneCount];
    private readonly Header?[] _heads = new Header?[LaneCount];
    // One producer per direction. The probe snapshots after shutdown.
    internal long[] Sent { get; } = new long[LaneCount];
    internal long[] Received { get; } = new long[LaneCount];
    private long _sent;
    private long _received;
    private int _active;
    private int _remaining;

    private readonly record struct Header(long Sequence, int Length);

    internal void Abort()
    {
        if (_stop.IsCancellationRequested)
            return;
        _stop.Cancel();
        foreach (var lane in lanes)
        {
            try
            {
                lane.Abort(QuicAbortDirection.Both, QuicTransport.StreamError);
            }
            catch (Exception ex) when (ex is QuicException or ObjectDisposedException)
            {
                // A concurrent peer close may already have terminated this stream.
            }
        }
    }

    // The pipe's final read lease has been released. Observe any speculative reads
    // and wait for the native write to give up its borrowed memory before disposal.
    internal async Task DrainAsync()
    {
        await _sender.WaitAsync().ConfigureAwait(false);
        foreach (var task in _pending)
            if (task is not null)
                await ((Task)task).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        _stop.Dispose();
    }

    internal async ValueTask<FlushResult> SubmitAsync(RpcFramePriority priority, ReadOnlyMemory<byte> frame,
        ReadOnlyMemory<ReadOnlyMemory<byte>> segments, CancellationToken caller, CancellationToken outputStop)
    {
        if ((uint)priority >= LaneCount)
            throw new ArgumentOutOfRangeException(nameof(priority));
        if (!_sender.Wait(0))
            throw new InvalidOperationException("A QUIC submission is still in flight or the session has closed.");
        try
        {
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(caller, outputStop, _stop.Token);
            attempt.CancelAfter(ProgressTimeout);
            var token = attempt.Token;
            token.ThrowIfCancellationRequested();
            var length = frame.Length;
            for (var i = 0; i < segments.Length; i++)
                length = checked(length + segments.Span[i].Length);
            if (length is < 1 or > MaxBatchBytes)
                throw new InvalidDataException("Invalid QUIC lane batch size.");

            var lane = lanes[(int)priority];
            BinaryPrimitives.WriteInt64BigEndian(_prefix, checked(++_sent));
            BinaryPrimitives.WriteInt32BigEndian(_prefix.AsSpan(sizeof(long)), length);
            await lane.WriteAsync(_prefix, token).ConfigureAwait(false);
            if (!frame.IsEmpty)
                await lane.WriteAsync(frame, token).ConfigureAwait(false);
            for (var i = 0; i < segments.Length; i++)
            {
                var segment = segments.Span[i];
                if (!segment.IsEmpty)
                    await lane.WriteAsync(segment, token).ConfigureAwait(false);
            }
            Sent[(int)priority]++;
            return new FlushResult(isCanceled: false, isCompleted: false);
        }
        catch (OperationCanceledException) when (outputStop.IsCancellationRequested && !caller.IsCancellationRequested)
        {
            Abort();
            return new FlushResult(isCanceled: true, isCompleted: false);
        }
        catch (OperationCanceledException ex) when (!caller.IsCancellationRequested && !_stop.IsCancellationRequested)
        {
            Abort();
            throw new TimeoutException("QUIC lane write timed out.", ex);
        }
        catch
        {
            // A truncated envelope cannot be retried, skipped or continued on another lane.
            Abort();
            throw;
        }
        finally
        {
            _sender.Release();
        }
    }

    private async Task<Header> ReadHeaderAsync(QuicStream lane)
    {
        var bytes = new byte[HeaderBytes];
        // Waiting for a completely idle lane is normal. Bound a header once started.
        var count = await lane.ReadAsync(bytes, _stop.Token).ConfigureAwait(false);
        if (count == 0)
            throw new EndOfStreamException("A QUIC lane closed before the session ended.");
        if (count != HeaderBytes)
        {
            using var partial = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            partial.CancelAfter(ProgressTimeout);
            await lane.ReadExactlyAsync(bytes.AsMemory(count), partial.Token).ConfigureAwait(false);
        }
        var length = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(sizeof(long)));
        if (length is < 1 or > MaxBatchBytes)
            throw new InvalidDataException("Invalid QUIC lane batch size.");
        return new Header(BinaryPrimitives.ReadInt64BigEndian(bytes), length);
    }

    private async ValueTask SelectAsync(CancellationTokenSource attempt)
    {
        var next = checked(_received + 1);
        var waitingForGap = false;
        while (true)
        {
            var selected = -1;
            var ready = 0;
            for (var i = 0; i < LaneCount; i++)
            {
                if (_heads[i] is null)
                {
                    var pending = _pending[i] ??= ReadHeaderAsync(lanes[i]);
                    if (!pending.IsCompleted)
                        continue;
                    var header = await pending.ConfigureAwait(false);
                    _pending[i] = null;
                    if (header.Sequence < next || _heads.Any(h => h?.Sequence == header.Sequence))
                        throw new InvalidDataException("Stale or duplicate QUIC lane sequence.");
                    _heads[i] = header;
                }

                ready++;
                if (_heads[i]!.Value.Sequence == next)
                    selected = i;
            }

            if (selected >= 0)
            {
                _active = selected;
                _remaining = _heads[selected]!.Value.Length;
                _heads[selected] = null;
                _received = next;
                return;
            }
            if (ready == LaneCount)
                throw new InvalidDataException("All QUIC lanes skipped the expected sequence.");
            if (ready != 0 && !waitingForGap)
            {
                waitingForGap = true;
                attempt.CancelAfter(ProgressTimeout);
            }
            await Task.WhenAny(_pending.OfType<Task<Header>>()).WaitAsync(attempt.Token).ConfigureAwait(false);
        }
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.IsEmpty)
            return 0;
        try
        {
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
            if (_remaining == 0)
                await SelectAsync(attempt).ConfigureAwait(false);
            // Do not fill a separate pipe or allocate the advertised length. Let the
            // parser pull large frames progressively, propagating QUIC backpressure.
            attempt.CancelAfter(ProgressTimeout);
            var count = await lanes[_active].ReadAsync(buffer[..Math.Min(_remaining, buffer.Length)], attempt.Token)
                .ConfigureAwait(false);
            if (count == 0)
                throw new EndOfStreamException("Incomplete QUIC lane payload.");
            _remaining -= count;
            if (_remaining == 0)
                Received[_active]++;
            return count;
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested && !_stop.IsCancellationRequested)
        {
            Abort();
            throw new TimeoutException("Missing QUIC lane sequence or incomplete data.", ex);
        }
        catch
        {
            Abort();
            throw;
        }
    }

    // Ordinary ITransportConnection.Output submissions share the same sequence space.
    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        _stop.Token.ThrowIfCancellationRequested();
        if (!buffer.IsEmpty)
            await SubmitAsync(RpcFramePriority.Request, buffer, default, cancellationToken, default).ConfigureAwait(false);
    }

    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
