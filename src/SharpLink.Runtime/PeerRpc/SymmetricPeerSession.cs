using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Pipelines;

namespace SharpLink.Runtime;

/// <summary>
/// Symmetric bidirectional Protocol v3 Peer RPC session (RFC-002):
/// enforces strict Dialer-odd / Listener-even RequestId parity, zero-tax unidirectional mode
/// when inbound dispatch is disabled, non-blocking Response completion decoupled from
/// inbound admission, priority lane anti-deadlock scheduling, and simultaneous GoAway draining.
/// </summary>
internal sealed class SymmetricPeerSession : IPeerSession
{
    private readonly PipeReader _input;
    private readonly PeerPrioritySendScheduler _sendScheduler;
    private readonly SharpLinkProtocolOptions _limits;
    private readonly RpcRouteTable<PeerServiceHandler>? _inboundRoutes;
    private readonly SemaphoreSlim? _inboundAdmission;
    private readonly ConcurrentDictionary<ulong, TaskCompletionSource<ReadOnlyMemory<byte>>> _outboundPending = new();
    private readonly ConcurrentDictionary<ulong, StreamAccumulator> _inboundStreams = new();
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly Task _readLoopTask;
    private readonly TaskCompletionSource _drainedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private long _nextOutboundId;
    private ulong _highestAcceptedPeerRequestId;
    private int _activeInboundCalls;
    private int _state = (int)PeerSessionState.Active;
    private int _localGoAwaySent;
    private int _peerGoAwayReceived;
    private int _disposed;
    private Exception? _fault;

    private sealed class StreamAccumulator
    {
        private readonly MemoryStream _buffer = new();
        public TaskCompletionSource<byte[]> Completed { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Append(ReadOnlySequence<byte> chunk)
        {
            foreach (var segment in chunk)
                _buffer.Write(segment.Span);
        }

        public void Complete() => Completed.TrySetResult(_buffer.ToArray());
        public void Fail(Exception ex) => Completed.TrySetException(ex);
    }

    public SymmetricPeerSession(
        string sessionId,
        string? peerId,
        PeerTransportRole transportRole,
        PipeReader input,
        PipeWriter output,
        bool enableBidirectionalInbound = true,
        int maxInboundConcurrentCalls = 64,
        int normalSendQueueBudgetBytes = 64 * 1024,
        SharpLinkProtocolOptions? limits = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);
        if (maxInboundConcurrentCalls <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxInboundConcurrentCalls));

        SessionId = sessionId;
        PeerId = peerId;
        TransportRole = transportRole;
        IsBidirectionalEnabled = enableBidirectionalInbound;
        _input = input;
        _limits = limits ?? new SharpLinkProtocolOptions();
        _sendScheduler = new PeerPrioritySendScheduler(output, normalSendQueueBudgetBytes);

        // Dialer allocates odd IDs (1, 3, 5, ...); Listener allocates even IDs (2, 4, 6, ...).
        _nextOutboundId = transportRole == PeerTransportRole.Dialer ? -1L : 0L;

        // Zero-tax unidirectional mode: leave inbound route table and admission null when disabled.
        if (enableBidirectionalInbound)
        {
            _inboundRoutes = new RpcRouteTable<PeerServiceHandler>();
            _inboundAdmission = new SemaphoreSlim(maxInboundConcurrentCalls, maxInboundConcurrentCalls);
        }

        _readLoopTask = Task.Run(ReadLoopAsync);
    }

    public string SessionId { get; }
    public string? PeerId { get; }
    public PeerTransportRole TransportRole { get; }
    public PeerSessionState State => (PeerSessionState)Volatile.Read(ref _state);
    public bool IsBidirectionalEnabled { get; }
    public int ActiveInboundCallCount => Volatile.Read(ref _activeInboundCalls);
    public int ActiveOutboundCallCount => _outboundPending.Count;
    internal bool HasInboundDispatchAllocated => _inboundRoutes is not null;

    /// <summary>Registers a local inbound handler and returns its 8-byte generational <see cref="RpcRouteId"/>.</summary>
    public RpcRouteId RegisterInboundHandler(PeerServiceHandler handler)
    {
        if (_inboundRoutes is null)
            throw new InvalidOperationException("Inbound Peer RPC dispatch is disabled on this unidirectional session.");
        return _inboundRoutes.Allocate(handler);
    }

    /// <summary>Allocates the next outbound RequestId strictly honoring Dialer-odd / Listener-even parity.</summary>
    internal ulong AllocateOutboundRequestId()
        => unchecked((ulong)Interlocked.Add(ref _nextOutboundId, 2));

    public async ValueTask<ReadOnlyMemory<byte>> InvokeRawAsync(
        RpcRouteId routeId,
        ReadOnlyMemory<byte> requestPayload,
        RpcFramePriority priority = RpcFramePriority.Request,
        CancellationToken cancellationToken = default)
    {
        if (State != PeerSessionState.Active)
        {
            throw _fault ?? new SharpLinkException(
                SharpLinkErrorCode.Unavailable,
                $"Peer session '{SessionId}' is in state {State} and cannot start new calls.");
        }

        var requestId = AllocateOutboundRequestId();
        var pending = new TaskCompletionSource<ReadOnlyMemory<byte>>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_outboundPending.TryAdd(requestId, pending))
            throw new InvalidOperationException($"Duplicate outbound RequestId {requestId}.");

        try
        {
            var writer = new ArrayBufferWriter<byte>(ProtocolV3Constants.HeaderBytes + ProtocolV3Constants.RequestPrefixBytes + requestPayload.Length);
            ProtocolV3FrameWriter.WriteRequestFrame(
                writer,
                requestId,
                routeId,
                requestPayload.Span,
                ProtocolV2FrameFlags.HasReturn,
                priority);
            await _sendScheduler.EnqueueAsync(writer.WrittenSpan.ToArray(), priority, cancellationToken).ConfigureAwait(false);
            return await pending.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            _outboundPending.TryRemove(requestId, out _);
            CheckDrained();
            throw;
        }
    }

    /// <summary>
    /// Streams raw chunks followed by <c>StreamComplete</c> on the <see cref="RpcFramePriority.BulkStream"/> lane,
    /// enforcing the Exp 2 same-lane FIFO invariant so EOF never overtakes payload chunks.
    /// </summary>
    public async ValueTask SendBulkStreamAsync(
        ulong streamRequestId,
        ushort streamId,
        ReadOnlyMemory<byte> data,
        int chunkSize,
        CancellationToken cancellationToken = default)
    {
        if (chunkSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(chunkSize));

        for (var offset = 0; offset < data.Length; offset += chunkSize)
        {
            var slice = data.Span.Slice(offset, Math.Min(chunkSize, data.Length - offset));
            var writer = new ArrayBufferWriter<byte>(ProtocolV3Constants.HeaderBytes + sizeof(ushort) + slice.Length);
            ProtocolV3FrameWriter.WriteHeader(
                writer,
                ProtocolV2FrameType.StreamData,
                ProtocolV2FrameFlags.None,
                RpcFramePriority.BulkStream,
                sizeof(ushort) + slice.Length,
                streamRequestId);
            var payload = writer.GetSpan(sizeof(ushort) + slice.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(payload, streamId);
            slice.CopyTo(payload[sizeof(ushort)..]);
            writer.Advance(sizeof(ushort) + slice.Length);
            await _sendScheduler.EnqueueAsync(writer.WrittenSpan.ToArray(), RpcFramePriority.BulkStream, cancellationToken)
                .ConfigureAwait(false);
        }

        var completeWriter = new ArrayBufferWriter<byte>(ProtocolV3Constants.HeaderBytes + sizeof(ushort));
        ProtocolV3FrameWriter.WriteStreamCompleteFrame(completeWriter, streamRequestId, streamId);
        await _sendScheduler.EnqueueAsync(completeWriter.WrittenSpan.ToArray(), RpcFramePriority.BulkStream, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Awaits completion of an inbound bulk stream identified by <paramref name="streamRequestId"/>.</summary>
    public Task<byte[]> WaitForInboundStreamAsync(ulong streamRequestId)
        => _inboundStreams.GetOrAdd(streamRequestId, static _ => new StreamAccumulator()).Completed.Task;

    public async ValueTask InitiateGoAwayAsync(
        SharpLinkErrorCode reason = SharpLinkErrorCode.Unavailable,
        string? message = null,
        CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _localGoAwaySent, 1) == 0)
        {
            Interlocked.CompareExchange(ref _state, (int)PeerSessionState.Draining, (int)PeerSessionState.Active);
            var lastAccepted = Volatile.Read(ref _highestAcceptedPeerRequestId);
            var writer = new ArrayBufferWriter<byte>(ProtocolV3Constants.HeaderBytes + sizeof(ulong) + sizeof(int));
            ProtocolV3FrameWriter.WriteHeader(
                writer,
                ProtocolV2FrameType.GoAway,
                ProtocolV2FrameFlags.None,
                RpcFramePriority.Control,
                sizeof(ulong) + sizeof(int),
                0);
            var span = writer.GetSpan(sizeof(ulong) + sizeof(int));
            BinaryPrimitives.WriteUInt64LittleEndian(span, lastAccepted);
            BinaryPrimitives.WriteInt32LittleEndian(span[8..12], (int)reason);
            writer.Advance(sizeof(ulong) + sizeof(int));
            await _sendScheduler.EnqueueAsync(writer.WrittenSpan.ToArray(), RpcFramePriority.Control, cancellationToken)
                .ConfigureAwait(false);
        }

        CheckDrained();
        await _drainedTcs.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task ReadLoopAsync()
    {
        var token = _lifetimeCts.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                var read = await _input.ReadAsync(token).ConfigureAwait(false);
                var buffer = read.Buffer;
                try
                {
                    while (ProtocolV3FrameParser.TryReadFrame(ref buffer, _limits, out var header, out var payload))
                        HandleFrame(header, payload);
                }
                finally
                {
                    _input.AdvanceTo(buffer.Start, buffer.End);
                }

                if (read.IsCompleted || read.IsCanceled)
                    break;
            }
        }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            FaultSession(error);
        }
        finally
        {
            if (_fault is null)
                FaultSession(new SharpLinkException(SharpLinkErrorCode.ConnectionClosed, "Peer transport closed."));
        }
    }

    private void HandleFrame(ProtocolV3FrameHeader header, ReadOnlySequence<byte> payload)
    {
        switch (header.Type)
        {
            case ProtocolV2FrameType.Response:
                // RFC-002 §4.2: Response completion NEVER waits on inbound admission!
                HandleResponseFrame(header, payload);
                break;

            case ProtocolV2FrameType.Request:
                HandleInboundRequestFrame(header, payload);
                break;

            case ProtocolV2FrameType.StreamData:
                HandleStreamDataFrame(header, payload);
                break;

            case ProtocolV2FrameType.StreamComplete:
                HandleStreamCompleteFrame(header);
                break;

            case ProtocolV2FrameType.GoAway:
                HandleGoAwayFrame(payload);
                break;

            default:
                throw ProtocolV2FrameParser.Violation($"Unsupported Peer RPC frame type {header.Type}.");
        }
    }

    private void HandleResponseFrame(ProtocolV3FrameHeader header, ReadOnlySequence<byte> payload)
    {
        if (!_outboundPending.TryRemove(header.RequestId, out var pending))
            return;

        if ((header.Flags & ProtocolV2FrameFlags.Error) != 0)
        {
            var code = payload.Length >= sizeof(int)
                ? (SharpLinkErrorCode)BinaryPrimitives.ReadInt32LittleEndian(payload.ToArray())
                : SharpLinkErrorCode.RemoteError;
            pending.TrySetException(new SharpLinkException(code, $"Peer returned error {code} for request {header.RequestId}."));
        }
        else
        {
            pending.TrySetResult(payload.ToArray());
        }

        CheckDrained();
    }

    private void HandleInboundRequestFrame(ProtocolV3FrameHeader header, ReadOnlySequence<byte> payload)
    {
        // Enforce strict Dialer-odd / Listener-even parity (RFC-002 §3.1).
        var expectedPeerOdd = TransportRole == PeerTransportRole.Listener;
        var actualOdd = (header.RequestId & 1UL) == 1UL;
        if (header.RequestId == 0 || actualOdd != expectedPeerOdd)
        {
            throw ProtocolV2FrameParser.Violation(
                $"Peer sent RequestId {header.RequestId} with invalid parity for {TransportRole} session.");
        }

        if (_inboundRoutes is null || _inboundAdmission is null)
        {
            throw ProtocolV2FrameParser.Violation(
                "Received inbound Request on a unidirectional session without Peer RPC inbound dispatch.");
        }

        if (Volatile.Read(ref _localGoAwaySent) != 0)
        {
            _ = SendErrorResponseAsync(header.RequestId, SharpLinkErrorCode.Unavailable);
            return;
        }

        if (!ProtocolV3FrameParser.TryReadRouteId(ref payload, out var routeId))
            throw ProtocolV2FrameParser.Violation("Inbound Peer Request carries an invalid RpcRouteId.");

        // Record highest accepted peer request ID monotonically for GoAway accounting.
        UpdateMax(ref _highestAcceptedPeerRequestId, header.RequestId);

        var bodyBytes = payload.ToArray();
        Interlocked.Increment(ref _activeInboundCalls);
        _ = DispatchInboundRequestAsync(header.RequestId, routeId, bodyBytes);
    }

    private async Task DispatchInboundRequestAsync(ulong requestId, RpcRouteId routeId, byte[] bodyBytes)
    {
        var token = _lifetimeCts.Token;
        var acquired = false;
        try
        {
            await _inboundAdmission!.WaitAsync(token).ConfigureAwait(false);
            acquired = true;

            if (!_inboundRoutes!.TryEnterDispatch(routeId, out var handler, out var lease))
            {
                await SendErrorResponseAsync(requestId, SharpLinkErrorCode.NotFound).ConfigureAwait(false);
                return;
            }

            ReadOnlyMemory<byte> result;
            using (lease)
            {
                var ctx = new PeerInboundCallContext(requestId, routeId, bodyBytes, this, token);
                result = await handler!(ctx).ConfigureAwait(false);
            }

            var writer = new ArrayBufferWriter<byte>(ProtocolV3Constants.HeaderBytes + result.Length);
            ProtocolV3FrameWriter.WriteResponseFrame(
                writer,
                requestId,
                result.Span,
                ProtocolV2FrameFlags.HasReturn,
                RpcFramePriority.UnaryResponse);
            await _sendScheduler.EnqueueAsync(writer.WrittenSpan.ToArray(), RpcFramePriority.UnaryResponse, token)
                .ConfigureAwait(false);
        }
        catch (SharpLinkException error)
        {
            await SendErrorResponseAsync(requestId, error.Code).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch
        {
            await SendErrorResponseAsync(requestId, SharpLinkErrorCode.RemoteError).ConfigureAwait(false);
        }
        finally
        {
            if (acquired)
                _inboundAdmission!.Release();
            Interlocked.Decrement(ref _activeInboundCalls);
            CheckDrained();
        }
    }

    private async ValueTask SendErrorResponseAsync(ulong requestId, SharpLinkErrorCode code)
    {
        try
        {
            Span<byte> err = stackalloc byte[sizeof(int)];
            BinaryPrimitives.WriteInt32LittleEndian(err, (int)code);
            var writer = new ArrayBufferWriter<byte>(ProtocolV3Constants.HeaderBytes + sizeof(int));
            ProtocolV3FrameWriter.WriteResponseFrame(
                writer,
                requestId,
                err,
                ProtocolV2FrameFlags.Error,
                RpcFramePriority.UnaryResponse);
            await _sendScheduler.EnqueueAsync(writer.WrittenSpan.ToArray(), RpcFramePriority.UnaryResponse, _lifetimeCts.Token)
                .ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private void HandleStreamDataFrame(ProtocolV3FrameHeader header, ReadOnlySequence<byte> payload)
    {
        if (payload.Length < sizeof(ushort))
            throw ProtocolV2FrameParser.Violation("StreamData frame missing streamId prefix.");
        var stream = _inboundStreams.GetOrAdd(header.RequestId, static _ => new StreamAccumulator());
        stream.Append(payload.Slice(sizeof(ushort)));
    }

    private void HandleStreamCompleteFrame(ProtocolV3FrameHeader header)
    {
        var stream = _inboundStreams.GetOrAdd(header.RequestId, static _ => new StreamAccumulator());
        stream.Complete();
    }

    private void HandleGoAwayFrame(ReadOnlySequence<byte> payload)
    {
        if (payload.Length < sizeof(ulong) + sizeof(int))
            throw ProtocolV2FrameParser.Violation("GoAway frame payload truncated.");

        Volatile.Write(ref _peerGoAwayReceived, 1);
        Interlocked.CompareExchange(ref _state, (int)PeerSessionState.Draining, (int)PeerSessionState.Active);
        CheckDrained();
    }

    private void CheckDrained()
    {
        if (Volatile.Read(ref _localGoAwaySent) == 0 && Volatile.Read(ref _peerGoAwayReceived) == 0)
            return;

        if (Volatile.Read(ref _activeInboundCalls) == 0 && _outboundPending.IsEmpty)
            _drainedTcs.TrySetResult();
    }

    private void FaultSession(Exception error)
    {
        Interlocked.CompareExchange(ref _fault, error, null);
        Volatile.Write(ref _state, (int)PeerSessionState.Closed);
        foreach (var (id, pending) in _outboundPending)
        {
            if (_outboundPending.TryRemove(id, out _))
                pending.TrySetException(error);
        }
        foreach (var (_, stream) in _inboundStreams)
            stream.Fail(error);
        _drainedTcs.TrySetResult();
    }

    private static void UpdateMax(ref ulong location, ulong value)
    {
        while (true)
        {
            var current = Volatile.Read(ref location);
            if (value <= current)
                return;
            if (Interlocked.CompareExchange(ref location, value, current) == current)
                return;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        Volatile.Write(ref _state, (int)PeerSessionState.Closed);
        _lifetimeCts.Cancel();
        try { await _readLoopTask.ConfigureAwait(false); }
        catch { }

        await _sendScheduler.DisposeAsync().ConfigureAwait(false);
        _inboundRoutes?.ClearAll();
        _inboundAdmission?.Dispose();
        _lifetimeCts.Dispose();
    }
}
