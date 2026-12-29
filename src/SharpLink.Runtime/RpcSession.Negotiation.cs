namespace SharpLink.Runtime;

internal sealed partial class RpcSession
{
    internal bool TryCompleteHandshake(NegotiatedSessionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (Volatile.Read(ref _protocolState).Phase != RpcSessionProtocolPhase.Handshaking)
            return false;
        if (Interlocked.CompareExchange(ref _handshakeCompletionStarted, 1, 0) != 0)
            return false;
        if (Volatile.Read(ref _protocolState).Phase != RpcSessionProtocolPhase.Handshaking)
            return false;

        StreamFlowController? flowController;
        try
        {
            flowController = ValidateAndCreateNegotiatedFlowController(options);
        }
        catch (Exception exception)
        {
            var protocolException = exception as SharpLinkException ??
                new SharpLinkException(
                    SharpLinkErrorCode.ProtocolViolation,
                    "Negotiated session initialization failed.",
                    exception);
            Fault(protocolException);
            throw protocolException;
        }

        var current = Volatile.Read(ref _protocolState);
        if (current.Phase != RpcSessionProtocolPhase.Handshaking)
            return false;
        var ready = new RpcSessionProtocolState(
            RpcSessionProtocolPhase.Ready,
            options,
            flowController);
        return ReferenceEquals(
            Interlocked.CompareExchange(ref _protocolState, ready, current),
            current);
    }

    internal void EnsureInboundFrameAllowed(
        ProtocolV2FrameType frameType,
        bool allowRequestWhileDraining = false)
    {
        var phase = Volatile.Read(ref _protocolState).Phase;
        if (Volatile.Read(ref _terminal) is { } terminal)
            throw terminal.Exception;
        if (frameType == ContractBindingWire.OneWayInputRequest &&
            (Role != RpcSessionRole.Server || NegotiatedOptions?.ProtocolMinorVersion != ContractBindingWire.Minor))
        {
            throw InvalidContractBindingFrame("Counted OneWay input requires its negotiated server Session.");
        }

        if (RpcSessionProtocolRules.IsFrameAllowed(phase, frameType) ||
            (phase == RpcSessionProtocolPhase.Draining &&
             ((allowRequestWhileDraining && ContractBindingWire.IsRequestFrame(frameType)) ||
              CanReceiveControlDuringDrain(frameType))))
        {
            return;
        }

        throw new SharpLinkProtocolViolationException(
            ProtocolViolationReason.ProtocolState,
            $"Frame {frameType} is not allowed while the session is {phase}.");
    }

    // GoAway can cross a control already in flight. Only allow the inbound
    // half of an existing protocol exchange here. The receiver still checks
    // the entire payload, operation number and any negotiated sub-capability.
    private bool CanReceiveControlDuringDrain(ProtocolV2FrameType type)
    {
        if (type == ProtocolV2FrameType.ContractManifest)
            return Role == RpcSessionRole.Client && (NegotiatedCapabilities & ProtocolV2Capabilities.ContractManifest) != 0;
        if (type == ProtocolV2FrameType.HealthCheck)
            return Role == RpcSessionRole.Server && (NegotiatedCapabilities & ProtocolV2Capabilities.HealthCheck) != 0;
        if (NegotiatedOptions?.ProtocolMinorVersion != ContractBindingWire.Minor)
            return false;
        return type switch
        {
            ContractBindingWire.Bind or ContractBindingWire.Release => Role == RpcSessionRole.Server,
            ContractBindingWire.BindAck => Role == RpcSessionRole.Client,
            ContractBindingWire.InventoryQuery or ContractBindingWire.InventoryReply => true,
            ContractBindingWire.TargetDeclaration => Role == RpcSessionRole.Server && SupportsVersionTargetDeclaration,
            ContractBindingWire.TargetDeclarationReply => Role == RpcSessionRole.Client && SupportsVersionTargetDeclaration,
            ContractBindingWire.Coordination => SupportsVersionCoordination,
            _ => false
        };
    }

    private StreamFlowController? ValidateAndCreateNegotiatedFlowController(
        NegotiatedSessionOptions options)
    {
        if (options.ProtocolMinorVersion < ProtocolV3Constants.MinimumCompatibleMinorVersion ||
            options.ProtocolMinorVersion > ProtocolV3Constants.MinorVersion)
        {
            throw NegotiationViolation(
                $"Negotiated protocol minor version {options.ProtocolMinorVersion} is outside the supported " +
                $"range [{ProtocolV3Constants.MinimumCompatibleMinorVersion}, {ProtocolV3Constants.MinorVersion}].");
        }
        if ((options.Capabilities & ~RpcSessionProtocolRules.RecognizedCapabilities) != 0)
            throw NegotiationViolation("Negotiated capabilities contain unknown bits.");
        if (options.MaxFramePayloadBytes < SharpLinkProtocolOptions.MinMaxFramePayloadBytes ||
            options.MaxFramePayloadBytes > RuntimeContext.Protocol.MaxFramePayloadBytes)
        {
            throw NegotiationViolation(
                $"Negotiated frame limit {options.MaxFramePayloadBytes} is outside the local protocol limits.");
        }
        if (options.StreamReceiveWindowBytes <= 0 || options.ConnectionReceiveWindowBytes <= 0)
            throw NegotiationViolation("Negotiated receive windows must be positive.");
        if (options.ConnectionReceiveWindowBytes < options.StreamReceiveWindowBytes)
            throw NegotiationViolation("The negotiated connection window cannot be smaller than the stream window.");
        if (options.StreamReceiveWindowBytes > RuntimeContext.FlowControl.StreamReceiveWindowBytes ||
            options.ConnectionReceiveWindowBytes > RuntimeContext.FlowControl.ConnectionReceiveWindowBytes)
        {
            throw NegotiationViolation("Negotiated receive windows exceed the local flow-control limits.");
        }

        var compressionNegotiated =
            (options.Capabilities & ProtocolV2Capabilities.Compression) != 0;
        if (compressionNegotiated != options.CompressionBinding.HasValue)
        {
            throw NegotiationViolation(
                "Negotiated compression capability and provider binding must be published together.");
        }
        if (options.CompressionBinding is { } binding)
            ValidateCompressionBinding(binding);

        if ((options.Capabilities & ProtocolV2Capabilities.FlowControl) == 0)
            return null;
        return new StreamFlowController(
            options.StreamReceiveWindowBytes,
            options.ConnectionReceiveWindowBytes,
            options.MaxFramePayloadBytes,
            RuntimeContext.Protocol.MaxConcurrentStreamsPerConnection);
    }

    private void ValidateCompressionBinding(SharpLinkCompressionProviderBinding binding)
    {
        if (binding.Provider is null)
            throw NegotiationViolation("Negotiated compression provider is missing.");
        try
        {
            SharpLinkCompressionProfile.Validate(binding.WireProfile, nameof(binding));
        }
        catch (ArgumentException exception)
        {
            throw NegotiationViolation("Negotiated compression profile is invalid.", exception);
        }
        if (!string.Equals(
                binding.WireProfile,
                binding.Provider.WireProfile,
                StringComparison.Ordinal))
        {
            throw NegotiationViolation(
                "Negotiated compression profile does not match its provider binding.");
        }

        foreach (var configured in RuntimeContext.Compression.ProviderBindings)
        {
            if (string.Equals(configured.WireProfile, binding.WireProfile, StringComparison.Ordinal) &&
                ReferenceEquals(configured.Provider, binding.Provider))
            {
                return;
            }
        }
        throw NegotiationViolation(
            "Negotiated compression binding is not owned by this runtime context.");
    }

    private static SharpLinkException NegotiationViolation(
        string message,
        Exception? innerException = null)
        => new SharpLinkProtocolViolationException(
            ProtocolViolationReason.MalformedFrame,
            message,
            innerException);

    private void EnsureOutboundFrameAllowed(
        RpcSessionProtocolPhase phase,
        ProtocolV2FrameType frameType,
        IRpcByteBufferWriter packet)
    {
        if (RpcSessionProtocolRules.IsFrameAllowed(phase, frameType))
            return;
        if (phase == RpcSessionProtocolPhase.Draining &&
            NegotiatedOptions?.ProtocolMinorVersion == ContractBindingWire.Minor &&
            (Role == RpcSessionRole.Server && IsDrainingServerControlReply(frameType, packet) ||
             Role == RpcSessionRole.Client && IsDrainingClientControlReply(frameType, packet)))
            return;
        if (phase == RpcSessionProtocolPhase.Draining && ContractBindingWire.IsRequestFrame(frameType))
        {
            throw new SharpLinkException(
                SharpLinkErrorCode.Unavailable,
                "The connection is draining and cannot start a new request.");
        }
        throw new OutboundFramePhaseException(phase, frameType);
    }

    internal void MarkDraining()
    {
        // A grant must never be installed between publishing Draining and
        // detaching the last control operation. Serialize with the same gate
        // used to validate replies. Terminal transitions can still win the CAS.
        lock (_preparedBindingGate)
        {
            var current = Volatile.Read(ref _protocolState);
            if (current.Phase != RpcSessionProtocolPhase.Ready)
                return;
            var draining = current.WithPhase(RpcSessionProtocolPhase.Draining);
            if (!ReferenceEquals(Interlocked.CompareExchange(ref _protocolState, draining, current), current))
                return;

            if (Role == RpcSessionRole.Client)
                DrainPendingContractBindLocked();
            DrainPendingVersionReadsLocked();
        }
        // Coordination observes the phase through a separate gate and may
        // inspect prepared grants. Do not nest those locks in the opposite order.
        DrainVersionCoordination();
    }

    private void TransitionProtocolPhaseToStopping()
    {
        while (true)
        {
            var current = Volatile.Read(ref _protocolState);
            if (current.Phase is RpcSessionProtocolPhase.Stopping or RpcSessionProtocolPhase.Terminal)
                return;
            var stopping = current.WithPhase(RpcSessionProtocolPhase.Stopping);
            if (ReferenceEquals(
                    Interlocked.CompareExchange(ref _protocolState, stopping, current),
                    current))
            {
                return;
            }
        }
    }

    private void TransitionProtocolPhaseToTerminal()
    {
        while (true)
        {
            var current = Volatile.Read(ref _protocolState);
            if (current.Phase == RpcSessionProtocolPhase.Terminal)
                return;
            var terminal = current.WithPhase(RpcSessionProtocolPhase.Terminal);
            if (ReferenceEquals(
                    Interlocked.CompareExchange(ref _protocolState, terminal, current),
                    current))
            {
                return;
            }
        }
    }
}

internal sealed class OutboundFramePhaseException(
    RpcSessionProtocolPhase phase, ProtocolV2FrameType frameType)
    : SharpLinkException(SharpLinkErrorCode.ProtocolViolation,
        $"Frame {frameType} is not allowed while the session is {phase}.")
{
    internal RpcSessionProtocolPhase Phase { get; } = phase;
    internal ProtocolV2FrameType FrameType { get; } = frameType;
}
