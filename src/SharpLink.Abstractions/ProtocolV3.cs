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
