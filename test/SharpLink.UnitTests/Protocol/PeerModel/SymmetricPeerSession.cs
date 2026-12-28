using System.Buffers.Binary;
using System.IO.Pipelines;

namespace SharpLink.UnitTests.Protocol;

/// <summary>Test model for symmetric RPC over already negotiated Protocol v3 pipes.</summary>
/// <remarks>
/// Production Peer RPC uses RpcSession and ReversePeerTransport in SharpLink.Runtime/PeerRpc.
/// SharpLinkClient.Peer.cs and SharpLinkServer.Peer.cs attach the reverse service host and client.
/// </remarks>
internal sealed partial class SymmetricPeerSession : IRawPeerSession
{
    private readonly Lock _gate = new();
    private readonly PipeReader _input;
    private readonly PipeWriter _output;
    private readonly PeerPrioritySendScheduler _sendScheduler;
    private readonly SharpLinkProtocolOptions _limits;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Task _readLoop;
    private readonly long _bufferBudget;
    private TaskCompletionSource? _changed;
    private Exception? _fault;
    private long _nextOutboundId;
    private ulong _highestAccepted;
    private ulong? _remoteWatermark;
    private bool _localGoAway;
    private int _state = (int)PeerSessionState.Active;

    public SymmetricPeerSession(
        string sessionId, string? peerId, PeerTransportRole transportRole,
        PipeReader input, PipeWriter output, bool enableBidirectionalInbound = true,
        int maxInboundConcurrentCalls = 64, int normalSendQueueBudgetBytes = 64 * 1024,
        SharpLinkProtocolOptions? limits = null, int maxCallbackDepth = 8,
        int maxBufferedBytes = 64 * 1024 * 1024)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxInboundConcurrentCalls);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBufferedBytes);
        if (maxCallbackDepth is < 0 or > 32)
            throw new ArgumentOutOfRangeException(nameof(maxCallbackDepth));
        if (transportRole is not (PeerTransportRole.Dialer or PeerTransportRole.Listener))
            throw new ArgumentOutOfRangeException(nameof(transportRole));

        SessionId = sessionId;
        PeerId = peerId;
        TransportRole = transportRole;
        _input = input;
        _output = output;
        _limits = limits?.CloneValidated() ?? new SharpLinkProtocolOptions();
        _bufferBudget = maxBufferedBytes;
        _nextOutboundId = transportRole == PeerTransportRole.Dialer ? -1L : 0L;
        _maxDepth = maxCallbackDepth;
        _inboundLimit = (int)Math.Min(_limits.MaxPendingRequestsPerConnection,
            Math.Max(64L, 4L * maxInboundConcurrentCalls * (maxCallbackDepth + 1)));
        if (enableBidirectionalInbound)
        {
            _inboundRoutes = new();
            _slots = new SemaphoreSlim[maxCallbackDepth + 1];
            for (var i = 0; i < _slots.Length; i++)
                _slots[i] = new SemaphoreSlim(maxInboundConcurrentCalls, maxInboundConcurrentCalls);
        }

        _sendScheduler = new PeerPrioritySendScheduler(output, normalSendQueueBudgetBytes, FaultSession);
        _readLoop = Task.Run(ReadLoopAsync);
    }

    public string SessionId { get; }
    public string? PeerId { get; }
    public PeerTransportRole TransportRole { get; }
    public PeerSessionState State => (PeerSessionState)Volatile.Read(ref _state);
    public bool IsBidirectionalEnabled => _inboundRoutes is not null;
    public int ActiveInboundCallCount { get { lock (_gate) return _inbound.Count; } }
    public int ActiveOutboundCallCount { get { lock (_gate) return _pending.Count; } }
    internal bool HasInboundDispatchAllocated => _inboundRoutes is not null;
    internal Task Completion => _readLoop;

    internal ulong AllocateOutboundRequestId()
        => unchecked((ulong)Interlocked.Add(ref _nextOutboundId, 2));

    private bool IsLocalId(ulong id) => (id & 1UL) == (TransportRole == PeerTransportRole.Dialer ? 1UL : 0UL);

    private static SharpLinkException Invalid(string message) => ProtocolV2FrameParser.Violation(message);
    private static SharpLinkException Exhausted(string message) => new(SharpLinkErrorCode.ResourceExhausted, message);
    private static SharpLinkException Closed() => new(SharpLinkErrorCode.ConnectionClosed, "Peer transport closed.");

    private void RequireActiveLocked()
    {
        if (_fault is not null)
            throw _fault;
        if (State != PeerSessionState.Active)
            throw new SharpLinkException(SharpLinkErrorCode.Unavailable, "Peer session is draining.");
    }

    private void PulseLocked()
    {
        _changed?.TrySetResult();
        _changed = null;
    }

    public async ValueTask InitiateGoAwayAsync(SharpLinkErrorCode reason = SharpLinkErrorCode.Unavailable,
        string? message = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (reason == SharpLinkErrorCode.Unknown || !Enum.IsDefined(reason))
            throw new ArgumentOutOfRangeException(nameof(reason));

        lock (_gate)
        {
            if (_fault is not null)
                throw _fault;
            if (!_localGoAway)
            {
                // Publish the cutoff and stop admission in the same critical section.
                var writer = new ArrayBufferWriter<byte>();
                ProtocolV3FrameWriter.WriteHeader(writer, ProtocolV2FrameType.GoAway, ProtocolV2FrameFlags.None,
                    RpcFramePriority.Control, sizeof(ulong) + sizeof(int), 0);
                WriteGoAwayPayload(writer, _highestAccepted, reason);
                _sendScheduler.Post(writer.WrittenSpan.ToArray(), RpcFramePriority.Control);
                _localGoAway = true;
                Volatile.Write(ref _state, (int)PeerSessionState.Draining);
            }
        }

        while (true)
        {
            Task? changed;
            lock (_gate)
            {
                if (_fault is not null)
                    throw _fault;
                changed = DrainedLocked() ? null :
                    (_changed ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            }
            if (changed is not null)
            {
                await changed.WaitAsync(cancellationToken).ConfigureAwait(false);
                continue;
            }

            await _sendScheduler.WaitForIdleAsync(cancellationToken).ConfigureAwait(false);
            lock (_gate)
            {
                if (_fault is not null)
                    throw _fault;
                if (DrainedLocked())
                    return;
            }
        }
    }

    private bool DrainedLocked() => _pending.Count == 0 && _inbound.Count == 0 &&
        _activeStreams.Count == 0 && _sending.Count == 0;

    private static void WriteGoAwayPayload(IBufferWriter<byte> writer, ulong cutoff, SharpLinkErrorCode reason)
    {
        var bytes = writer.GetSpan(12);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, cutoff);
        BinaryPrimitives.WriteInt32LittleEndian(bytes[8..], (int)reason);
        writer.Advance(12);
    }

    private void HandleGoAway(ReadOnlySequence<byte> payload)
    {
        var reader = new SequenceReader<byte>(payload);
        if (!reader.TryReadLittleEndian(out long last) || !reader.TryReadLittleEndian(out int reason) ||
            !reader.End || reason == 0 || !Enum.IsDefined((SharpLinkErrorCode)reason))
            throw Invalid("Invalid peer GoAway payload.");
        var cutoff = unchecked((ulong)last);
        if (cutoff != 0 && !IsLocalId(cutoff))
            throw Invalid("Peer GoAway has a cutoff of the wrong parity.");
        lock (_gate)
        {
            if (_fault is not null)
                return;
            if (_remoteWatermark is { } previous && cutoff > previous)
                throw Invalid("Peer GoAway cutoff increased.");
            _remoteWatermark = cutoff;
            Volatile.Write(ref _state, (int)PeerSessionState.Draining);
            foreach (var pair in _pending)
            {
                if (pair.Key <= cutoff)
                    continue;
                var rejected = new SharpLinkException((SharpLinkErrorCode)reason,
                    $"Peer did not accept request {pair.Key} before GoAway.");
                pair.Value.Fail(rejected);
                CancelStreamsLocked(pair.Key, rejected);
            }
        }
    }

    private async Task ReadLoopAsync()
    {
        var token = _lifetime.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                var read = await _input.ReadAsync(token).ConfigureAwait(false);
                var buffer = read.Buffer;
                try
                {
                    while (!token.IsCancellationRequested &&
                        ProtocolV3FrameParser.TryReadFrame(ref buffer, _limits, out var header, out var payload))
                        HandleFrame(header, payload);
                    if (read.IsCompleted && !buffer.IsEmpty)
                        throw Invalid("Peer transport ended inside a frame.");
                }
                finally
                {
                    _input.AdvanceTo(buffer.Start, buffer.End);
                }
                if (read.IsCompleted || read.IsCanceled)
                    break;
            }
        }
        catch (Exception error)
        {
            FaultSession(error);
        }
        finally
        {
            FaultSession(Closed());
            await _sendScheduler.DisposeAsync().ConfigureAwait(false);
            try { await _output.CompleteAsync().ConfigureAwait(false); }
            finally { await _input.CompleteAsync().ConfigureAwait(false); }
        }
    }

    private void HandleFrame(ProtocolV3FrameHeader header, ReadOnlySequence<byte> payload)
    {
        var control = header.Type is ProtocolV2FrameType.GoAway or ProtocolV2FrameType.Ping or ProtocolV2FrameType.Pong;
        if (control != (header.RequestId == 0))
            throw Invalid("Invalid peer frame request identifier.");
        if ((control || header.Type is ProtocolV2FrameType.Cancel or ProtocolV2FrameType.StreamData) &&
            header.Flags != ProtocolV2FrameFlags.None)
            throw Invalid("Unexpected flags on a peer control or data frame.");

        switch (header.Type)
        {
            case ProtocolV2FrameType.Request:
                HandleRequest(header, payload);
                break;
            case ProtocolV2FrameType.Response:
                HandleResponse(header, payload);
                break;
            case ProtocolV2FrameType.Cancel:
                HandleCancel(header.RequestId, payload);
                break;
            case ProtocolV2FrameType.StreamData:
            case ProtocolV2FrameType.StreamComplete:
                HandleStream(header, payload);
                break;
            case ProtocolV2FrameType.GoAway:
                HandleGoAway(payload);
                break;
            case ProtocolV2FrameType.Ping:
            case ProtocolV2FrameType.Pong:
                if (!payload.IsEmpty)
                    throw Invalid("Peers require an empty heartbeat.");
                if (header.Type == ProtocolV2FrameType.Ping)
                {
                    var writer = new ArrayBufferWriter<byte>();
                    ProtocolV3FrameWriter.WriteHeader(writer, ProtocolV2FrameType.Pong, ProtocolV2FrameFlags.None,
                        RpcFramePriority.Control, 0, 0);
                    _sendScheduler.Post(writer.WrittenSpan.ToArray(), RpcFramePriority.Control);
                }
                break;
            default:
                throw Invalid($"Unsupported peer frame {header.Type}.");
        }
    }

    private void FaultSession(Exception error)
    {
        lock (_gate)
        {
            if (_fault is not null)
                return;
            _fault = error;
            Volatile.Write(ref _state, (int)PeerSessionState.Closed);
            foreach (var pending in _pending.Values)
                pending.Fail(error);
            foreach (var call in _inbound.Values)
                call.Cancel(ProtocolV2CancelReason.Unspecified);
            FailStreamsLocked(error);
            _inboundRoutes?.ClearAll();
            PulseLocked();
        }
        _sendScheduler.Abort(error);
        _lifetime.Cancel();
    }

    public async ValueTask DisposeAsync()
    {
        FaultSession(Closed());
        await _readLoop.ConfigureAwait(false);
    }
}
