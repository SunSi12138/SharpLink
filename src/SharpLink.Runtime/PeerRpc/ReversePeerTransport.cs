namespace SharpLink.Runtime;

/// <summary>
/// A logical reverse direction on one authenticated physical transport. Its reader owns
/// a bounded inbox, never the socket. Its logical pump submits complete encoded frames to
/// the physical send pump. No second reader or writer can race the physical transport.
/// </summary>
internal sealed partial class ReversePeerTransport : ITransportConnection
{
    // Logical control frames have no RPC request parity (binding transactions also
    // have their own sequence space). 0x40..0x50 and 0xb4..0xbe are the corresponding
    // reverse control opcodes. Unknown opcodes remain errors in the ordinary parser.
    private const byte ControlDirection = 0x40;
    internal const ProtocolV2FrameType ReverseGoAway =
        (ProtocolV2FrameType)((byte)ProtocolV2FrameType.GoAway ^ ControlDirection);
    internal const ProtocolV2FrameType ReverseManifest =
        (ProtocolV2FrameType)((byte)ProtocolV2FrameType.ContractManifest ^ ControlDirection);
    private readonly Pipe _inbox;
    private readonly TaskCompletionSource? _dialerPublished;
    private readonly Lock _gate = new();
    private bool _closed;
    private ValueTask<FlushResult>? _pendingFlush;

    internal ReversePeerTransport(RpcSession physical)
    {
        Physical = physical;
        if (physical.Role == RpcSessionRole.Client)
            _dialerPublished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var high = (long)physical.RuntimeContext.FlowControl.ConnectionReceiveWindowBytes +
                   physical.RuntimeContext.FlowControl.MaxSendQueueBytes +
                   physical.NegotiatedMaxFramePayloadBytes;
        _inbox = new Pipe(new System.IO.Pipelines.PipeOptions(pauseWriterThreshold: high,
            resumeWriterThreshold: high / 2, useSynchronizationContext: false));
    }

    internal RpcSession Physical { get; }

    // The dialer forwards reverse handshake frames during its own overflow
    // binds. Only a committed connection has an owner that can drain callbacks.
    internal void PublishDialer() => _dialerPublished!.TrySetResult();
    internal Task WaitForDialerPublicationAsync(CancellationToken ct)
        => _dialerPublished!.Task.WaitAsync(ct);

    // The listener snapshots the outer identity before starting the reverse client.
    // The reverse handshake authenticates the listener independently.
    internal DateTimeOffset? RequestCredentialExpiresAt { get; set; }
    internal void ConfigureProtocol(SharpLinkProtocolOptions options)
    {
        var limits = Physical.RuntimeContext.Protocol;
        options.MaxFramePayloadBytes = Physical.NegotiatedMaxFramePayloadBytes;
        options.HandshakeTimeout = limits.HandshakeTimeout;
        options.MaxHandshakeBindEntries = limits.MaxHandshakeBindEntries;
        // The physical handshake has already established this bound in both directions.
        options.KnownPeerHandshakeFramePayloadBytes = Physical.NegotiatedMaxFramePayloadBytes;
        options.MaxMethodRoutesPerConnection = limits.MaxMethodRoutesPerConnection;
        options.MaxMetadataBytes = limits.MaxMetadataBytes;
        options.MaxErrorMessageBytes = limits.MaxErrorMessageBytes;
        options.MaxPendingRequestsPerConnection = limits.MaxPendingRequestsPerConnection;
        options.MaxConcurrentStreamsPerConnection = limits.MaxConcurrentStreamsPerConnection;
    }

    public string Id => Physical.Id;
    public EndPoint? LocalEndPoint => Physical.LocalEndPoint;
    public EndPoint? RemoteEndPoint => Physical.RemoteEndPoint;
    public PipeReader Input => _inbox.Reader;
    // The logical pump forwards directly to the physical pump. A fallback must never write
    // directly to the socket or silently discard data.
    public PipeWriter Output { get; } = new UnsupportedWriter();

    private static bool UsesParity(ProtocolV2FrameType type) => type is
        ProtocolV2FrameType.Request or ContractBindingWire.OneWayInputRequest or
        ProtocolV2FrameType.Response or ProtocolV2FrameType.Cancel or
        ProtocolV2FrameType.StreamData or ProtocolV2FrameType.StreamComplete or
        ProtocolV2FrameType.WindowUpdate or ProtocolV2FrameType.HealthCheck or
        ProtocolV2FrameType.HealthResponse;

    internal static void EncodeDirection(Span<byte> frame)
    {
        if (!UsesParity((ProtocolV2FrameType)frame[1]))
            frame[1] ^= ControlDirection;
        else if ((BinaryPrimitives.ReadUInt64LittleEndian(frame[8..]) & 1) != 0)
            throw Invalid("Reverse calls require even request IDs.");
    }

    // Invoked only by the owner of the physical PipeReader. A partial frame is left
    // untouched so that the reader can ask the transport for the remaining bytes.
    internal bool TryForward(ref ReadOnlySequence<byte> buffer, out bool incomplete)
    {
        incomplete = false;
        const int size = ProtocolV3Constants.HeaderBytes;
        if (buffer.Length < size)
            return false;
        Span<byte> header = stackalloc byte[size];
        buffer.Slice(0, size).CopyTo(header);
        var type = (ProtocolV2FrameType)header[1];
        if (UsesParity(type))
        {
            var id = BinaryPrimitives.ReadUInt64LittleEndian(header[8..]);
            if (id == 0)
                throw Invalid("Peer call ID must not be zero.");
            var reverse = (id & 1) == 0;
            if (ContractBindingWire.IsRequestFrame(type) &&
                reverse != (Physical.TransportRole == PeerTransportRole.Dialer))
                throw Invalid("Request ID has the wrong parity for its transport role.");
            if (!reverse)
                return false;
        }
        else
        {
            if (header[1] is not (>= 0x40 and <= 0x50 or >= 0xb4 and <= 0xbe))
                return false;
            header[1] ^= ControlDirection;
            if (UsesParity((ProtocolV2FrameType)header[1]))
                throw Invalid("Call frames cannot use reverse control opcodes.");
        }

        var length = BinaryPrimitives.ReadInt32LittleEndian(header[4..]);
        if (header[0] != ProtocolV3Constants.Magic || (uint)length > Physical.NegotiatedMaxFramePayloadBytes)
            throw Invalid("Invalid reverse peer frame header.");
        if (buffer.Length < size + length)
        {
            incomplete = true;
            return true;
        }

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            if (_pendingFlush is { } pending)
            {
                // Never wait on the physical reader or write over a pending flush.
                // Clear ownership before GetResult, which can itself throw.
                if (!pending.IsCompleted)
                    throw new SharpLinkException(SharpLinkErrorCode.ResourceExhausted, "Reverse peer inbox is full.");
                _pendingFlush = null;
                CheckFlush(pending.GetAwaiter().GetResult());
            }

            var writer = _inbox.Writer;
            writer.Write(header);
            foreach (var segment in buffer.Slice(size, length))
                writer.Write(segment.Span);
            var flush = writer.FlushAsync();
            // Pipe already published this complete frame to the reverse reader.
            // Crossing the pause threshold only blocks the next reverse write.
            // Forward responses and credits can still pass on the physical input.
            if (flush.IsCompleted)
                CheckFlush(flush.GetAwaiter().GetResult());
            else
                _pendingFlush = flush;
        }
        Physical.MarkActive();
        buffer = buffer.Slice(size + length);
        return true;
    }

    private static void CheckFlush(FlushResult result)
    {
        if (result.IsCanceled || result.IsCompleted)
            throw new SharpLinkException(SharpLinkErrorCode.ConnectionClosed, "Reverse peer was closed.");
    }

    private static SharpLinkException Invalid(string message)
        => new SharpLinkProtocolViolationException(ProtocolViolationReason.MalformedFrame, message);

    public async ValueTask DisposeAsync()
    {
        ValueTask<FlushResult>? pending;
        lock (_gate)
        {
            if (_closed)
                return;
            _closed = true;
            pending = _pendingFlush;
            _pendingFlush = null;
        }
        try
        {
            try
            {
                // Closing the reader releases a writer paused on its high watermark.
                // The resulting completed flag is expected during local shutdown.
                await _inbox.Reader.CompleteAsync().ConfigureAwait(false);
                if (pending is { } flush)
                    await flush.ConfigureAwait(false);
            }
            finally
            {
                await _inbox.Writer.CompleteAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            if (Physical.IsConnected)
                Physical.NotifyDisconnected();
        }
    }

    private sealed class UnsupportedWriter : PipeWriter
    {
        public override void Advance(int bytes) => throw new NotSupportedException();
        public override Memory<byte> GetMemory(int sizeHint = 0) => throw new NotSupportedException();
        public override Span<byte> GetSpan(int sizeHint = 0) => throw new NotSupportedException();
        public override ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public override void CancelPendingFlush() { }
        public override void Complete(Exception? exception = null) { }
    }
}
