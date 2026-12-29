namespace SharpLink.Runtime;

/// <summary>
/// Configures protocol safety limits applied independently by each SharpLink client or server.
/// </summary>
/// <example>
/// <code>
/// var client = SharpLinkClientBuilder.Create()
///     .UseProtocol(options =&gt; options.MaxFramePayloadBytes = 8 * 1024 * 1024);
/// </code>
/// </example>
public sealed class SharpLinkProtocolOptions
{
    /// <summary>The default maximum frame payload size: 4 MiB.</summary>
    public const int DefaultMaxFramePayloadBytes = 4 * 1024 * 1024;

    /// <summary>The minimum supported maximum frame payload size: 1 KiB.</summary>
    public const int MinMaxFramePayloadBytes = 1024;

    /// <summary>The largest configurable maximum frame payload size: 64 MiB.</summary>
    public const int MaxMaxFramePayloadBytes = 64 * 1024 * 1024;

    /// <summary>The default maximum metadata or handshake authentication payload size: 16 KiB.</summary>
    public const int DefaultMaxMetadataBytes = 16 * 1024;

    /// <summary>The default maximum remote error message size: 64 KiB.</summary>
    public const int DefaultMaxErrorMessageBytes = 64 * 1024;

    /// <summary>The hard maximum pending-request table capacity per physical Client connection.</summary>
    public const int MaximumPendingRequestsPerConnection = 1024 * 1024;

    /// <summary>Gets or sets the largest payload accepted for a single protocol frame.</summary>
    public int MaxFramePayloadBytes { get; set; } = DefaultMaxFramePayloadBytes;

    /// <summary>
    /// Gets or sets the frame payload budget known to be accepted by every peer before negotiation.
    /// The client fits both binding offers and replies within the smaller of this and its own frame
    /// limit. Leave the 1 KiB default for unknown peers. Remaining declarations use ordinary Bind.
    /// </summary>
    public int KnownPeerHandshakeFramePayloadBytes { get; set; } = MinMaxFramePayloadBytes;

    /// <summary>
    /// Gets or sets the server limit on active method routes across all bindings in one session.
    /// The default is 65,536. Values up to 16,777,215 are supported. A single binding still
    /// carries at most 65,536 methods and must fit the negotiated frame size.
    /// </summary>
    public int MaxMethodRoutesPerConnection { get; set; } = ContractBindingWire.MaxMethodRoutes;

    /// <summary>Maximum contract and method counts piggybacked on a single handshake. Use zero for post-handshake binds only.</summary>
    public int MaxHandshakeBindEntries { get; set; } = ProtocolV3Constants.DefaultMaxHandshakeBindEntries;

    /// <summary>
    /// Requires a PortableOnly handshake and server-side proof for every bound contract.
    /// Connections with earlier endpoints or reverse RPC cannot use this mode.
    /// </summary>
    public bool RequirePortableWireProfile { get; set; }

    /// <summary>Gets or sets the maximum metadata size in bytes.</summary>
    public int MaxMetadataBytes { get; set; } = DefaultMaxMetadataBytes;

    /// <summary>Gets or sets the maximum remote error message size in bytes.</summary>
    public int MaxErrorMessageBytes { get; set; } = DefaultMaxErrorMessageBytes;

    /// <summary>Gets or sets the positive RPC handshake timeout, up to 2,147,483,647 milliseconds.</summary>
    public TimeSpan HandshakeTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Gets or sets the maximum pending requests on one connection.</summary>
    public int MaxPendingRequestsPerConnection { get; set; } = 65_536;

    /// <summary>Gets or sets the maximum active streams on one connection.</summary>
    public int MaxConcurrentStreamsPerConnection { get; set; } = 1_024;

    /// <summary>Validates all configured protocol limits.</summary>
    public void Validate()
    {
        if (MaxFramePayloadBytes is < MinMaxFramePayloadBytes or > MaxMaxFramePayloadBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(MaxFramePayloadBytes),
                $"MaxFramePayloadBytes must be between {MinMaxFramePayloadBytes} and {MaxMaxFramePayloadBytes} bytes.");
        }

        if (KnownPeerHandshakeFramePayloadBytes is < MinMaxFramePayloadBytes or > MaxMaxFramePayloadBytes)
            throw new ArgumentOutOfRangeException(nameof(KnownPeerHandshakeFramePayloadBytes));
        if (MaxMethodRoutesPerConnection < 1 || MaxMethodRoutesPerConnection > RpcRouteId.MaxSlotIndex)
            throw new ArgumentOutOfRangeException(nameof(MaxMethodRoutesPerConnection));
        if (MaxHandshakeBindEntries is < 0 or > ushort.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(MaxHandshakeBindEntries));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxMetadataBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxErrorMessageBytes);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(HandshakeTimeout, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(HandshakeTimeout, SharpLinkTimer.MaximumDelay);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxPendingRequestsPerConnection);
        if (MaxPendingRequestsPerConnection > MaximumPendingRequestsPerConnection)
        {
            throw new ArgumentOutOfRangeException(
                nameof(MaxPendingRequestsPerConnection),
                $"MaxPendingRequestsPerConnection cannot exceed {MaximumPendingRequestsPerConnection}.");
        }
        if (!BitOperations.IsPow2(MaxPendingRequestsPerConnection))
            throw new ArgumentException("MaxPendingRequestsPerConnection must be a power of two.", nameof(MaxPendingRequestsPerConnection));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxConcurrentStreamsPerConnection);
    }

    /// <summary>Creates a validated copy that is isolated from later builder mutations.</summary>
    public SharpLinkProtocolOptions CloneValidated()
    {
        Validate();
        return new SharpLinkProtocolOptions
        {
            MaxFramePayloadBytes = MaxFramePayloadBytes,
            MaxHandshakeBindEntries = MaxHandshakeBindEntries,
            KnownPeerHandshakeFramePayloadBytes = KnownPeerHandshakeFramePayloadBytes,
            MaxMethodRoutesPerConnection = MaxMethodRoutesPerConnection,
            RequirePortableWireProfile = RequirePortableWireProfile,
            MaxMetadataBytes = MaxMetadataBytes,
            MaxErrorMessageBytes = MaxErrorMessageBytes,
            HandshakeTimeout = HandshakeTimeout,
            MaxPendingRequestsPerConnection = MaxPendingRequestsPerConnection,
            MaxConcurrentStreamsPerConnection = MaxConcurrentStreamsPerConnection
        };
    }
}
