using Microsoft.AspNetCore.Http;

namespace SharpLink.Interop.JsonRpc;

/// <summary>Message boundaries for both directions of a JSON-RPC standard I/O session.</summary>
public enum JsonRpcStdioFraming
{
    /// <summary>One UTF-8 JSON value per line, compatible with SharpLink 4.0.</summary>
    Ndjson = 0,
    /// <summary>ASCII headers terminated by CRLF CRLF, followed by Content-Length bytes of UTF-8 JSON.</summary>
    ContentLength = 1
}

/// <summary>Limits and authorization policy for a JSON-RPC gateway.</summary>
public sealed class JsonRpcBridgeOptions
{
    /// <summary>Maximum size in bytes of each JSON message or batch and each intermediate SharpPack payload.</summary>
    /// <remarks>
    /// The gateway checks incoming and normal outgoing UTF-8 JSON independently of each binary argument list,
    /// result or stream item it encodes or forwards. For example, a string may fit in UTF-8 JSON but exceed
    /// the same limit when encoded as UTF-16LE in SharpPack.
    /// <para/>
    /// Standalone errors have a separate 16 KiB budget. Stream control and completion messages use the larger of
    /// this limit and 16 KiB. Allow at least <c>Math.Max(MaxJsonPayloadBytes, 16384)</c> bytes per
    /// outgoing JSON document in transport and client limits, plus any framing such as an NDJSON newline.
    /// </remarks>
    public int MaxJsonPayloadBytes { get; init; } = 1024 * 1024;

    /// <summary>Standard I/O framing. Defaults to newline-delimited JSON.</summary>
    public JsonRpcStdioFraming StdioFraming { get; init; } = JsonRpcStdioFraming.Ndjson;

    /// <summary>Maximum nesting depth when parsing incoming JSON, including callback replies.</summary>
    /// <remarks>Outgoing documents can be deeper, for example a schema response.</remarks>
    public int MaxJsonDepth { get; init; } = 32;

    /// <summary>Maximum requests in one batch.</summary>
    public int MaxBatchSize { get; init; } = 32;

    /// <summary>Maximum messages running concurrently on one bidirectional connection.</summary>
    public int MaxConcurrentRequests { get; init; } = 64;

    /// <summary>Maximum concurrently active output streams on each session.</summary>
    public int MaxActiveStreams { get; init; } = 8;

    /// <summary>Initial and maximum outstanding item credit per stream.</summary>
    public int StreamWindow { get; init; } = 16;

    /// <summary>Maximum bytes per streams/1 item, applied to JSON and to its encoded payload.</summary>
    public int MaxStreamItemBytes { get; init; } = 1024 * 1024;

    /// <summary>Maximum bytes of queued stream payloads across a session, in both directions.</summary>
    public int MaxBufferedStreamBytes { get; init; } = 16 * 1024 * 1024;

    /// <summary>Metadata keys explicitly allowed through native proxy and schema mounts.</summary>
    public IReadOnlyCollection<string> ForwardedMetadataKeys { get; init; } = [];

    /// <summary>Maximum outstanding reverse requests per session.</summary>
    /// <remarks>Also bounds pending stream acknowledgements, including cancelled openings
    /// retained for up to RequestTimeout to match late stream IDs.</remarks>
    public int MaxPendingCallbacks { get; init; } = 32;

    /// <summary>Maximum duration of one call or stream, including admission and credit waits.</summary>
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>Maximum combined request metadata size in bytes.</summary>
    /// <remarks>The same limit separately bounds response metadata written by a directly registered
    /// service. The gateway validates those writes locally and omits them from JSON responses.</remarks>
    public int MaxMetadataBytes { get; init; } = 8192;

    /// <summary>Maximum size in bytes of the opaque authentication payload.</summary>
    public int MaxCredentialBytes { get; init; } = 8192;

    /// <summary>Server handshake verifier. Required on non-loopback HTTP and WebSocket connections.</summary>
    public ISharpLinkServerAuthenticator? Authenticator { get; init; }

    /// <summary>Explicit HTTP credential extractor. The default supplies an empty payload.</summary>
    public Func<HttpContext, ReadOnlyMemory<byte>>? ExtractCredentials { get; init; }

    /// <summary>Exact WebSocket origins allowed when the client sends Origin. Defaults to none.</summary>
    public IReadOnlyCollection<string> AllowedOrigins { get; init; } = [];

    /// <summary>Optional per-method policy receiving verified authentication facts and the full method name.</summary>
    public Func<SharpLinkAuthenticationContext?, string, bool>? Authorize { get; init; }

    /// <summary>Configures the gateway's SharpLink admission controller. The default permits 256 concurrent calls.</summary>
    public Action<SharpLinkAdmissionControlOptions>? ConfigureAdmission { get; init; }

    /// <summary>Optionally shares the live admission policy of a caller-owned SharpLink server.</summary>
    /// <remarks>
    /// Direct services, binary handlers and discovery first pass the gateway's own limits, then the
    /// server's current policy. Forwarded proxies pass only the gateway and their upstream server.
    /// The gateway never starts, reconfigures or stops this server.
    /// </remarks>
    public ISharpLinkServer? AdmissionServer { get; init; }

    /// <summary>Optional built-in registry shared with a SharpLink listener. The default is gateway-local.</summary>
    /// <remarks>Only authenticated sessions with at least one authorized reverse contract are published.</remarks>
    public ISharpLinkPeerRegistry? PeerRegistry { get; init; }

    /// <summary>Enables schema methods. Network discovery also requires an authenticated identity context.</summary>
    public bool EnableSchemaIntrospection { get; init; }

    /// <summary>Allows schema discovery without an identity on an explicitly trusted local pipe.</summary>
    /// <remarks>Still requires EnableSchemaIntrospection and all configured policies. Does not affect HTTP or WebSocket.</remarks>
    public bool TrustStdioForSchemaIntrospection { get; init; }

    /// <summary>Optional contract visibility policy applied to all schema queries.</summary>
    public Func<SharpLinkAuthenticationContext?, string, bool>? CanDiscover { get; init; }

    /// <summary>Includes exception messages in replies. Use only with trusted peers.</summary>
    public bool EnableDetailedErrors { get; init; }

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxJsonPayloadBytes);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaxJsonPayloadBytes, int.MaxValue / 8);
        if (!Enum.IsDefined(StdioFraming)) throw new ArgumentOutOfRangeException(nameof(StdioFraming));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxJsonDepth);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaxJsonDepth, 128);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxBatchSize);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxConcurrentRequests);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxActiveStreams);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(StreamWindow);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxStreamItemBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxBufferedStreamBytes);
        ArgumentNullException.ThrowIfNull(ForwardedMetadataKeys);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxPendingCallbacks);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxMetadataBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxCredentialBytes);
        ArgumentOutOfRangeException.ThrowIfLessThan(RequestTimeout, TimeSpan.FromMilliseconds(1));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(RequestTimeout, TimeSpan.FromMilliseconds(int.MaxValue));
        ArgumentNullException.ThrowIfNull(AllowedOrigins);
        if (AdmissionServer is not null and not SharpLinkServer)
            throw new ArgumentException("A server built by SharpLinkServerBuilder is required.", nameof(AdmissionServer));
    }
}

/// <summary>Maps <see cref="SharpLinkErrorCode"/> values to standardized JSON-RPC 2.0 error codes (RFC-004 §3.4).</summary>
public static class JsonRpcErrorCodeMapper
{
    /// <summary>Converts a <see cref="SharpLinkErrorCode"/> into its canonical JSON-RPC 2.0 integer error code.</summary>
    public static int ToJsonRpcCode(SharpLinkErrorCode code) => code switch
    {
        SharpLinkErrorCode.ProtocolViolation => -32600,
        SharpLinkErrorCode.Unimplemented or SharpLinkErrorCode.NotFound => -32601,
        SharpLinkErrorCode.InvalidArgument or SharpLinkErrorCode.OutOfRange => -32602,
        SharpLinkErrorCode.Cancelled => -32001,
        SharpLinkErrorCode.DeadlineExceeded => -32002,
        SharpLinkErrorCode.Unavailable or SharpLinkErrorCode.Aborted or
            SharpLinkErrorCode.RouteRetired or SharpLinkErrorCode.NotPrepared => -32003,
        SharpLinkErrorCode.ResourceExhausted => -32004,
        SharpLinkErrorCode.AuthenticationRejected => -32005,
        SharpLinkErrorCode.AuthenticationExpired => -32006,
        SharpLinkErrorCode.AuthorizationDenied or SharpLinkErrorCode.PermissionDenied => -32007,
        _ => -32603
    };
}
