using System.Buffers.Binary;
using SharpLink.Sdk;

namespace SharpLink.UnitTests.Protocol;

// Pipe-based test model. Production peer traffic uses RpcSession and ReversePeerTransport.
internal sealed partial class SymmetricPeerSession
{
    internal readonly record struct StreamResult(byte[] Body, SharpLinkMetadata? Trailers);
    private readonly record struct StreamKey(ulong Request, ushort Stream);
    private readonly record struct Terminal(StreamResult Result, Exception? Error, long Size);

    private sealed class IncomingStream
    {
        internal readonly MemoryStream Buffer = new();
        internal readonly TaskCompletionSource<Terminal> Completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Claimed;
    }

    private readonly Dictionary<StreamKey, IncomingStream> _activeStreams = [];
    private readonly Dictionary<StreamKey, CancellationTokenSource> _sending = [];
    private readonly Dictionary<StreamKey, Terminal> _completed = [];
    private readonly Queue<StreamKey> _completionOrder = [];
    private readonly HashSet<ulong> _cancelledStreams = [];
    private readonly Queue<ulong> _cancellationOrder = [];
    private long _bufferedBytes;
    private long _sendingBytes;

    internal int ActiveIncomingStreamCount { get { lock (_gate) return _activeStreams.Count; } }
    internal long BufferedStreamBytes { get { lock (_gate) return _bufferedBytes; } }

    // Existing single-stream callers use stream 1. Named streams register independent waiters.
    public async Task<byte[]> WaitForInboundStreamAsync(ulong streamRequestId, ushort streamId = 1,
        CancellationToken cancellationToken = default)
        => (await WaitForInboundStreamResultAsync(streamRequestId, streamId, cancellationToken)
            .ConfigureAwait(false)).Body;

    internal async Task<StreamResult> WaitForInboundStreamResultAsync(ulong streamRequestId, ushort streamId,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfZero(streamRequestId);
        cancellationToken.ThrowIfCancellationRequested();
        var key = new StreamKey(streamRequestId, streamId);
        Task<Terminal> task;
        lock (_gate)
        {
            if (_fault is not null)
                throw _fault;
            if (_cancelledStreams.Contains(key.Request))
                throw new SharpLinkException(SharpLinkErrorCode.Cancelled, "Peer stream was cancelled.");
            if (_completed.Remove(key, out var completed))
            {
                _bufferedBytes -= completed.Size;
                return Unwrap(completed);
            }
            if (!_activeStreams.TryGetValue(key, out var stream))
            {
                if (!_inbound.ContainsKey(key.Request) && !_pending.ContainsKey(key.Request))
                    RequireActiveLocked();
                stream = CreateStreamLocked(key);
            }
            if (stream.Claimed)
                throw new InvalidOperationException("This peer stream already has a receiver.");
            stream.Claimed = true;
            task = stream.Completion.Task;
        }

        try
        {
            return Unwrap(await task.WaitAsync(cancellationToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            lock (_gate)
            {
                if (_activeStreams.TryGetValue(key, out var stream) && stream.Completion.Task == task)
                    FinishLocked(key, stream, null, new OperationCanceledException(cancellationToken));
            }
            PostCancel(streamRequestId, ProtocolV2CancelReason.ConsumerAbandoned);
            throw;
        }
    }

    private static StreamResult Unwrap(Terminal terminal)
    {
        if (terminal.Error is not null)
            throw terminal.Error;
        return terminal.Result;
    }

    private IncomingStream CreateStreamLocked(StreamKey key)
    {
        if (_activeStreams.Count >= _limits.MaxConcurrentStreamsPerConnection)
            throw Exhausted("Peer inbound stream capacity exceeded.");
        var stream = new IncomingStream();
        _activeStreams.Add(key, stream);
        return stream;
    }

    private void HandleStream(ProtocolV3FrameHeader header, ReadOnlySequence<byte> payload)
    {
        var reader = new SequenceReader<byte>(payload);
        if (!reader.TryReadLittleEndian(out short streamBits))
            throw Invalid("Missing peer stream identifier.");
        var key = new StreamKey(header.RequestId, unchecked((ushort)streamBits));
        payload = payload.Slice(sizeof(ushort));
        var complete = header.Type == ProtocolV2FrameType.StreamComplete;
        SharpLinkMetadata? trailers = null;
        SharpLinkException? error = null;
        if (complete)
        {
            ValidateResultFlags(header.Flags, ProtocolV2FrameFlags.None);
            trailers = ProtocolV3FrameParser.ReadOptionalMetadata(ref payload, header.Flags, _limits.MaxMetadataBytes);
            if ((header.Flags & ProtocolV2FrameFlags.Error) != 0)
                error = ReadError(header.Flags, payload);
            else if (!payload.IsEmpty)
                throw Invalid("Unexpected bytes after peer stream trailers.");
        }

        lock (_gate)
        {
            if (_fault is not null || _cancelledStreams.Contains(key.Request))
                return;
            if (_completed.ContainsKey(key))
                throw Invalid("Received data after peer stream completion.");
            if (!_activeStreams.TryGetValue(key, out var stream))
            {
                if (_localGoAway && !_inbound.ContainsKey(key.Request) && !_pending.ContainsKey(key.Request))
                    return;
                stream = CreateStreamLocked(key);
            }
            if (complete)
            {
                FinishLocked(key, stream, trailers, error);
                return;
            }

            while (_bufferedBytes + payload.Length > _bufferBudget && _completionOrder.Count != 0)
                EvictLocked();
            if (_bufferedBytes + payload.Length > _bufferBudget)
                throw Exhausted("Peer receive stream byte budget exceeded.");
            foreach (var segment in payload)
                stream.Buffer.Write(segment.Span);
            _bufferedBytes += payload.Length;
        }
    }

    private void FinishLocked(StreamKey key, IncomingStream stream, SharpLinkMetadata? trailers, Exception? error)
    {
        _activeStreams.Remove(key);
        var size = stream.Buffer.Length;
        var result = error is null ? new StreamResult(stream.Buffer.ToArray(), trailers) : default;
        stream.Buffer.Dispose();
        var terminal = new Terminal(result, error, size);
        if (stream.Claimed)
        {
            _bufferedBytes -= size;
            stream.Completion.TrySetResult(terminal);
        }
        else
        {
            // A stream may finish before its request handler is scheduled. Retain only a bounded
            // number of unclaimed completions, sharing the same byte budget as active streams.
            while (_completionOrder.Count >= Math.Min(64, _limits.MaxConcurrentStreamsPerConnection))
                EvictLocked();
            _completed.Add(key, terminal);
            _completionOrder.Enqueue(key);
        }
        PulseLocked();
    }

    private void EvictLocked()
    {
        if (_completed.Remove(_completionOrder.Dequeue(), out var expired))
            _bufferedBytes -= expired.Size;
    }

    private void CancelStreamsLocked(ulong request, Exception error)
    {
        // Cancel is request-scoped. Suppress racing chunks so that a cancelled stream cannot
        // reappear as an orphan and prevent GoAway from draining the session.
        if (_cancelledStreams.Add(request))
        {
            _cancellationOrder.Enqueue(request);
            if (_cancellationOrder.Count > Math.Min(4096, _limits.MaxPendingRequestsPerConnection))
                _cancelledStreams.Remove(_cancellationOrder.Dequeue());
        }
        foreach (var pair in _activeStreams)
            if (pair.Key.Request == request)
                FinishLocked(pair.Key, pair.Value, null, error);
        foreach (var pair in _completed)
        {
            if (pair.Key.Request != request)
                continue;
            _completed.Remove(pair.Key);
            _bufferedBytes -= pair.Value.Size;
        }
        foreach (var pair in _sending)
            if (pair.Key.Request == request)
                pair.Value.Cancel();
    }

    private void FailStreamsLocked(Exception error)
    {
        foreach (var stream in _activeStreams.Values)
        {
            stream.Buffer.Dispose();
            stream.Completion.TrySetResult(new Terminal(default, error, 0));
        }
        foreach (var stop in _sending.Values)
            stop.Cancel();
        _activeStreams.Clear();
        _completed.Clear();
        _completionOrder.Clear();
        _cancelledStreams.Clear();
        _cancellationOrder.Clear();
        _bufferedBytes = 0;
    }

    public async ValueTask SendBulkStreamAsync(ulong streamRequestId, ushort streamId,
        ReadOnlyMemory<byte> data, int chunkSize, CancellationToken cancellationToken = default,
        SharpLinkMetadata? trailers = null)
    {
        ArgumentOutOfRangeException.ThrowIfZero(streamRequestId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(chunkSize);
        cancellationToken.ThrowIfCancellationRequested();
        chunkSize = Math.Min(chunkSize, _limits.MaxFramePayloadBytes - sizeof(ushort));
        var totalLength = data.Length;
        var end = new ArrayBufferWriter<byte>();
        ProtocolV3FrameWriter.WriteStreamCompleteFrame(end, streamRequestId, streamId, trailers, _limits.MaxMetadataBytes);
        if (end.WrittenCount - ProtocolV3Constants.HeaderBytes > _limits.MaxFramePayloadBytes)
            throw Exhausted("Peer stream trailers exceed the frame limit.");

        var key = new StreamKey(streamRequestId, streamId);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        lock (_gate)
        {
            if (_fault is not null)
                throw _fault;
            if (!_inbound.ContainsKey(key.Request) && !_pending.ContainsKey(key.Request))
                RequireActiveLocked();
            if (_cancelledStreams.Contains(key.Request))
                throw new SharpLinkException(SharpLinkErrorCode.Cancelled, "Peer stream was cancelled.");
            if (_sending.Count >= _limits.MaxConcurrentStreamsPerConnection || _sendingBytes + data.Length > _bufferBudget)
                throw Exhausted("Peer outgoing stream capacity exceeded.");
            if (!_sending.TryAdd(key, stop))
                throw new InvalidOperationException("This peer stream already has a sender.");
            _sendingBytes += data.Length;
        }
        try
        {
            while (!data.IsEmpty)
            {
                var length = Math.Min(chunkSize, data.Length);
                var writer = new ArrayBufferWriter<byte>(ProtocolV3Constants.HeaderBytes + sizeof(ushort) + length);
                ProtocolV3FrameWriter.WriteHeader(writer, ProtocolV2FrameType.StreamData, ProtocolV2FrameFlags.None,
                    RpcFramePriority.BulkStream, sizeof(ushort) + length, streamRequestId);
                BinaryPrimitives.WriteUInt16LittleEndian(writer.GetSpan(2), streamId);
                writer.Advance(2);
                writer.Write(data.Span[..length]);
                await _sendScheduler.EnqueueAsync(writer.WrittenSpan.ToArray(), RpcFramePriority.BulkStream,
                    stop.Token).ConfigureAwait(false);
                data = data[length..];
            }
            await _sendScheduler.EnqueueAsync(end.WrittenSpan.ToArray(), RpcFramePriority.BulkStream,
                stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            if (cancellationToken.IsCancellationRequested)
                PostCancel(streamRequestId, ProtocolV2CancelReason.UserCancellation);
            throw;
        }
        finally
        {
            lock (_gate)
            {
                _sending.Remove(key);
                _sendingBytes -= totalLength;
                PulseLocked();
            }
        }
    }
}
