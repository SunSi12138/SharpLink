using System.Runtime.InteropServices;

namespace SharpLink.Abstractions;

/// <summary>Defines the fixed SharpLink Protocol v3 wire constants (RFC-001).</summary>
internal static class ProtocolV3Constants
{
    /// <summary>Protocol v3 frame magic (<c>0x8A</c>), distinct from Protocol v2 (<c>0x89</c>).</summary>
    public const byte Magic = 0x8A;

    /// <summary>Fixed naturally aligned frame header size in bytes.</summary>
    public const int HeaderBytes = 16;

    /// <summary>Fixed request routing prefix size in bytes (8-byte <see cref="RpcRouteId"/>).</summary>
    public const int RequestPrefixBytes = 8;

    /// <summary>Current Protocol v3 major version.</summary>
    public const ushort MajorVersion = 3;

    /// <summary>Current Protocol v3 minor version.</summary>
    public const ushort MinorVersion = 0;

    /// <summary>Lowest negotiable revision within the v3 wire generation.</summary>
    public const ushort MinimumCompatibleMinorVersion = 0;

    /// <summary>Default hard upper bound for piggybacked handshake contract bind entries.</summary>
    public const int DefaultMaxHandshakeBindEntries = 256;
}

/// <summary>Protocol v3 negotiated capability flags (RFC-001..RFC-004).</summary>
[Flags]
internal enum ProtocolV3Capabilities : ulong
{
    /// <summary>No optional capabilities enabled.</summary>
    None = 0,
    /// <summary>Supports request metadata headers.</summary>
    Metadata = 1UL << 0,
    /// <summary>Supports optional response headers and stream completion trailers.</summary>
    ResponseMetadata = 1UL << 1,
    /// <summary>Supports negotiated payload compression.</summary>
    Compression = 1UL << 2,
    /// <summary>Supports stream and connection receive-window flow control.</summary>
    FlowControl = 1UL << 3,
    /// <summary>Supports protocol-level health checks.</summary>
    HealthCheck = 1UL << 4,
    /// <summary>Supports explicit cancel reason codes.</summary>
    CancellationReason = 1UL << 5,
    /// <summary>Supports symmetric bidirectional Peer RPC over one connection (RFC-002).</summary>
    PeerRpc = 1UL << 6,
    /// <summary>Supports the cross-language Portable Wire Profile (RFC-001 / RFC-004).</summary>
    PortableWireProfile = 1UL << 7,
    /// <summary>Supports .NET extension wire types such as UnsafeBlit and Half.</summary>
    DotNetExtensions = 1UL << 8,
    /// <summary>Supports pure-data contract schema introspection (RFC-003).</summary>
    SchemaIntrospection = 1UL << 9,
    /// <summary>Supports same-session dual-generation canary routing (RFC-003).</summary>
    DualGenerationCanary = 1UL << 10
}

/// <summary>Parsed 16-byte naturally aligned Protocol v3 frame header.</summary>
/// <param name="Type">The protocol frame type.</param>
/// <param name="Flags">Optional frame semantics.</param>
/// <param name="Priority">The transport scheduling priority lane.</param>
/// <param name="RequestId">The connection-scoped request identifier, or zero for connection frames.</param>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
internal readonly record struct ProtocolV3FrameHeader(
    ProtocolV2FrameType Type,
    ProtocolV2FrameFlags Flags,
    RpcFramePriority Priority,
    ulong RequestId);

/// <summary>Declares one contract desired for zero-RTT handshake piggyback binding.</summary>
/// <param name="ContractId">The deterministic 64-bit contract identifier.</param>
/// <param name="MethodSignatureHashes">Per-method structural signature hashes ordered by local method slot.</param>
/// <param name="Required">When <see langword="true"/>, handshake fails with <see cref="SharpLinkErrorCode.FailedPrecondition"/> if binding cannot be satisfied.</param>
internal readonly record struct ProtocolV3DesiredContractBind(
    long ContractId,
    ReadOnlyMemory<ulong> MethodSignatureHashes,
    bool Required = false);

/// <summary>Reports the server's zero-RTT binding outcome for one desired contract.</summary>
/// <param name="ContractId">The deterministic 64-bit contract identifier.</param>
/// <param name="Generation">The bound server contract generation, or zero when binding failed.</param>
/// <param name="FailureCode"><see langword="null"/> on success, or the machine-readable rejection code.</param>
/// <param name="RouteIds">Bound 8-byte generational <see cref="RpcRouteId"/> handles ordered by local method slot.</param>
internal readonly record struct ProtocolV3BoundContractResult(
    long ContractId,
    ulong Generation,
    SharpLinkErrorCode? FailureCode,
    ReadOnlyMemory<RpcRouteId> RouteIds)
{
    /// <summary>Gets whether the zero-RTT binding succeeded.</summary>
    public bool IsSuccess => !FailureCode.HasValue;
}

/// <summary>Protocol v3 handshake request with optional zero-RTT contract bind declarations.</summary>
/// <param name="MinorVersion">The highest Protocol v3 minor version supported by the dialer.</param>
/// <param name="SupportedCapabilities">Optional Protocol v3 capabilities supported by the dialer.</param>
/// <param name="RequiredCapabilities">Capabilities required by the dialer.</param>
/// <param name="MaxFramePayloadBytes">The largest frame payload accepted by the dialer.</param>
/// <param name="StreamReceiveWindowBytes">Initial per-stream receive window.</param>
/// <param name="ConnectionReceiveWindowBytes">Initial aggregate connection receive window.</param>
/// <param name="AuthenticationPayload">Opaque authentication credentials.</param>
/// <param name="DesiredContracts">Optional contracts requested for zero-RTT handshake piggyback binding.</param>
internal readonly record struct ProtocolV3HandshakeRequest(
    ushort MinorVersion,
    ProtocolV3Capabilities SupportedCapabilities,
    ProtocolV3Capabilities RequiredCapabilities,
    int MaxFramePayloadBytes,
    int StreamReceiveWindowBytes,
    int ConnectionReceiveWindowBytes,
    ReadOnlyMemory<byte> AuthenticationPayload,
    ReadOnlyMemory<ProtocolV3DesiredContractBind> DesiredContracts = default);

/// <summary>Protocol v3 handshake response with negotiated capabilities and zero-RTT bound routes.</summary>
/// <param name="MinorVersion">The negotiated Protocol v3 minor version.</param>
/// <param name="NegotiatedCapabilities">Capabilities enabled for the session.</param>
/// <param name="MaxFramePayloadBytes">The negotiated maximum frame payload size.</param>
/// <param name="StreamReceiveWindowBytes">Negotiated per-stream receive window.</param>
/// <param name="ConnectionReceiveWindowBytes">Negotiated aggregate connection receive window.</param>
/// <param name="BoundContracts">Zero-RTT binding results corresponding to the request's desired contracts.</param>
internal readonly record struct ProtocolV3HandshakeResponse(
    ushort MinorVersion,
    ProtocolV3Capabilities NegotiatedCapabilities,
    int MaxFramePayloadBytes,
    int StreamReceiveWindowBytes,
    int ConnectionReceiveWindowBytes,
    ReadOnlyMemory<ProtocolV3BoundContractResult> BoundContracts = default);
