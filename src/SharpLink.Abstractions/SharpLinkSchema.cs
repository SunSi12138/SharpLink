namespace SharpLink.Abstractions;

/// <summary>
/// Opts a contract interface into compile-time pure-data schema generation for runtime
/// introspection without ever transmitting executable assemblies (RFC-003 Part B).
/// </summary>
[AttributeUsage(AttributeTargets.Interface, AllowMultiple = false, Inherited = false)]
public sealed class SharpLinkDiscoverableAttribute : Attribute
{
    /// <summary>Gets or sets an optional logical version label exposed in the pure-data schema.</summary>
    public string? Version { get; init; }
}

/// <summary>Language-neutral wire type classification for pure-data contract schemas (RFC-001 / RFC-003).</summary>
public enum SchemaTypeKind : byte
{
    /// <summary>Unset / invalid type kind.</summary>
    Unknown = 0,
    /// <summary>Boolean (1 byte).</summary>
    Bool = 1,
    /// <summary>Signed 32-bit little-endian integer.</summary>
    Int32 = 2,
    /// <summary>Signed 64-bit little-endian integer.</summary>
    Int64 = 3,
    /// <summary>IEEE-754 64-bit little-endian floating point.</summary>
    Float64 = 4,
    /// <summary>Length-prefixed UTF-8 string.</summary>
    String = 5,
    /// <summary>Length-prefixed opaque byte sequence.</summary>
    Bytes = 6,
    /// <summary>Positional composite struct / record defined by ordered fields.</summary>
    Struct = 7,
    /// <summary>Length-prefixed homogeneous array referencing an element type index.</summary>
    Array = 8,
    /// <summary>Nullable wrapper referencing an inner type index.</summary>
    Nullable = 9
}

/// <summary>Describes one positional field inside a <see cref="SchemaTypeKind.Struct"/> definition.</summary>
/// <param name="Slot">Zero-based positional wire slot index.</param>
/// <param name="Name">External field name used for JSON/dynamic adaptation.</param>
/// <param name="TypeIndex">Index into <see cref="SharpLinkContractSchema.Types"/>.</param>
public readonly record struct SchemaFieldDescriptor(int Slot, string Name, int TypeIndex);

/// <summary>Describes one pure-data type node in a contract schema DAG.</summary>
/// <param name="Name">Logical type name.</param>
/// <param name="Kind">Wire type classification.</param>
/// <param name="IsPortable">Whether the type belongs to the cross-language Portable Wire Profile.</param>
/// <param name="ElementTypeIndex">Target type index for <see cref="SchemaTypeKind.Array"/> or <see cref="SchemaTypeKind.Nullable"/>, or -1.</param>
/// <param name="Fields">Ordered fields for <see cref="SchemaTypeKind.Struct"/> types.</param>
public readonly record struct SchemaTypeDescriptor(
    string Name,
    SchemaTypeKind Kind,
    bool IsPortable = true,
    int ElementTypeIndex = -1,
    IReadOnlyList<SchemaFieldDescriptor>? Fields = null);

/// <summary>Describes one RPC method inside a pure-data contract schema.</summary>
/// <param name="Name">Logical method name.</param>
/// <param name="MethodId">Deterministic 64-bit method identifier.</param>
/// <param name="SignatureHash">Structural method signature hash for additive compatibility.</param>
/// <param name="RequestTypeIndex">Index of the request payload type in <see cref="SharpLinkContractSchema.Types"/>, or -1 for empty.</param>
/// <param name="ResponseTypeIndex">Index of the response payload type in <see cref="SharpLinkContractSchema.Types"/>, or -1 for empty/OneWay.</param>
/// <param name="IsOneWay">Whether the method is fire-and-forget (OneWay).</param>
public readonly record struct SchemaMethodDescriptor(
    string Name,
    long MethodId,
    ulong SignatureHash,
    int RequestTypeIndex,
    int ResponseTypeIndex,
    bool IsOneWay = false);

/// <summary>Pure-data, non-executable description of one SharpLink RPC contract (RFC-003 Part B).</summary>
/// <param name="ContractName">Logical contract name (e.g. <c>Pricing</c>).</param>
/// <param name="Version">Logical contract version label.</param>
/// <param name="ContractId">Deterministic 64-bit contract identifier.</param>
/// <param name="Types">Closed DAG of pure-data type descriptors.</param>
/// <param name="Methods">Methods exposed by the contract.</param>
public sealed record SharpLinkContractSchema(
    string ContractName,
    string Version,
    long ContractId,
    IReadOnlyList<SchemaTypeDescriptor> Types,
    IReadOnlyList<SchemaMethodDescriptor> Methods);

/// <summary>Hard resource bounds enforced when validating untrusted pure-data contract schemas (RFC-003 §3.2).</summary>
public sealed class SharpLinkSchemaValidationOptions
{
    /// <summary>Maximum serialized schema payload size in bytes (default 256 KiB).</summary>
    public int MaxSchemaBytes { get; init; } = 256 * 1024;

    /// <summary>Maximum number of type descriptors allowed per schema (default 512).</summary>
    public int MaxTypes { get; init; } = 512;

    /// <summary>Maximum permitted type nesting depth (default 32).</summary>
    public int MaxNestingDepth { get; init; } = 32;

    /// <summary>Maximum number of methods allowed per contract schema (default 256).</summary>
    public int MaxMethods { get; init; } = 256;
}

/// <summary>Resource limits and feature switches for the JSON-RPC 2.0 boundary bridge (RFC-004).</summary>
public sealed class JsonRpcBridgeOptions
{
    /// <summary>Maximum JSON request payload size in bytes (default 1 MiB).</summary>
    public int MaxJsonPayloadBytes { get; init; } = 1024 * 1024;

    /// <summary>Maximum JSON nesting depth (default 32).</summary>
    public int MaxJsonDepth { get; init; } = 32;

    /// <summary>Maximum number of items permitted in a JSON-RPC batch request (default 32).</summary>
    public int MaxBatchSize { get; init; } = 32;

    /// <summary>Whether opt-in <c>sharplink.schema.list</c> and <c>sharplink.schema.get</c> methods are exposed (default false).</summary>
    public bool EnableSchemaIntrospection { get; init; }

    /// <summary>Whether detailed internal exception messages may be returned to callers (default false).</summary>
    public bool EnableDetailedErrors { get; init; }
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
        SharpLinkErrorCode.Unavailable or SharpLinkErrorCode.Aborted => -32003,
        SharpLinkErrorCode.ResourceExhausted => -32004,
        SharpLinkErrorCode.AuthenticationRejected => -32005,
        SharpLinkErrorCode.AuthenticationExpired => -32006,
        SharpLinkErrorCode.AuthorizationDenied or SharpLinkErrorCode.PermissionDenied => -32007,
        _ => -32603
    };
}
