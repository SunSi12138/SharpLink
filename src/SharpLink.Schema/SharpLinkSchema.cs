namespace SharpLink.Schema;

/// <summary>RPC invocation shape for contract discovery.</summary>
public enum SchemaMethodKind : byte
{
    /// <summary>A single request and response.</summary>
    Unary = 0,
    /// <summary>A notification with no reply.</summary>
    OneWay = 1,
    /// <summary>A stream of client inputs.</summary>
    ClientStream = 2,
    /// <summary>A stream of server outputs.</summary>
    ServerStream = 3,
    /// <summary>Bidirectional streaming.</summary>
    Duplex = 4,
    /// <summary>Named input streams.</summary>
    NamedStream = 5
}

/// <summary>Describes one positional field inside a <see cref="SchemaTypeKind.Struct"/> definition.</summary>
/// <param name="Slot">Zero-based positional wire slot index.</param>
/// <param name="Name">External field name used for JSON/dynamic adaptation.</param>
/// <param name="TypeIndex">Index into <see cref="SharpLinkContractSchema.Types"/>.</param>
/// <param name="FieldId">Tagged member identifier, or zero for positional fields.</param>
/// <param name="IsNullable">Whether the logical field is declared nullable.</param>
/// <param name="IsLengthDelimited">Whether to frame this payload with a 32-bit length.</param>
/// <param name="IsRequired">Whether the tagged decoder requires this field to be present.</param>
public readonly record struct SchemaFieldDescriptor(
    int Slot, string Name, int TypeIndex, uint FieldId = 0, bool IsNullable = false, bool IsLengthDelimited = false,
    bool IsRequired = false);

/// <summary>Describes one pure-data type node in a contract schema DAG.</summary>
/// <param name="Name">Logical type name.</param>
/// <param name="Kind">Wire type classification.</param>
/// <param name="IsPortable">Whether the type belongs to the cross-language Portable Wire Profile.</param>
/// <param name="ElementTypeIndex">Element, map value, enum backing type or nullable value index, otherwise -1.</param>
/// <param name="Fields">Ordered fields for <see cref="SchemaTypeKind.Struct"/> types.</param>
/// <param name="KeyTypeIndex">Index of the key type for maps, otherwise -1.</param>
/// <param name="ElementNullable">Whether the declared collection element or map value can be null.</param>
public readonly record struct SchemaTypeDescriptor(
    string Name,
    SchemaTypeKind Kind,
    bool IsPortable = true,
    int ElementTypeIndex = -1,
    IReadOnlyList<SchemaFieldDescriptor>? Fields = null,
    int KeyTypeIndex = -1,
    bool ElementNullable = false);

/// <summary>Describes one RPC method inside a pure-data contract schema.</summary>
/// <param name="Name">Logical method name.</param>
/// <param name="MethodId">Deterministic 64-bit method identifier.</param>
/// <param name="SignatureHash">Structural method signature hash for additive compatibility.</param>
/// <param name="RequestTypeIndex">Index of the request payload type in <see cref="SharpLinkContractSchema.Types"/>, or -1 for empty.</param>
/// <param name="ResponseTypeIndex">Index of the response payload type in <see cref="SharpLinkContractSchema.Types"/>, or -1 for empty/OneWay.</param>
/// <param name="IsOneWay">Whether the method is fire-and-forget (OneWay).</param>
/// <param name="Kind">Invocation shape. IsOneWay also identifies legacy notification descriptors.</param>
/// <param name="IsIdempotent">Whether repeated calls have the same effect.</param>
/// <param name="StreamParameterName">Optional name of the single input stream.</param>
/// <param name="Streams">Ordered named input streams with item type references.</param>
/// <param name="ResponseNullable">Whether the declared response can be null.</param>
/// <param name="HasCancellationToken">Whether the generated method accepts a cancellation token.</param>
/// <param name="HasTimeoutAttribute">Whether the contract declares a timeout, including a parameterless timeout.</param>
/// <param name="TimeoutTicks">The explicit timeout in ticks, or null to use the default policy.</param>
/// <param name="ParameterLayout">For mixed input, one v per value and s per stream in declaration order.</param>
/// <param name="HasStreamResponse">Distinguishes a streamed result on a named, multi-input RPC.</param>
public readonly record struct SchemaMethodDescriptor(
    string Name,
    long MethodId,
    ulong SignatureHash,
    int RequestTypeIndex,
    int ResponseTypeIndex,
    bool IsOneWay = false,
    SchemaMethodKind Kind = SchemaMethodKind.Unary,
    bool IsIdempotent = false,
    string? StreamParameterName = null,
    IReadOnlyList<SchemaFieldDescriptor>? Streams = null,
    bool ResponseNullable = false,
    bool HasCancellationToken = false,
    bool HasTimeoutAttribute = false,
    long? TimeoutTicks = null,
    string? ParameterLayout = null,
    bool HasStreamResponse = false)
{
    /// <summary>
    /// Gets the 128-bit identity of the chosen method codecs as lowercase hexadecimal.
    /// Generated bindings combine it with the reachable schema. Offline descriptions may omit it.
    /// </summary>
    public string? CodecIdentity { get; init; }
}

/// <summary>Pure-data, non-executable description of one SharpLink RPC contract (RFC-003 Part B).</summary>
/// <param name="ContractName">Logical contract name (e.g. <c>Pricing</c>).</param>
/// <param name="Version">Logical contract version label.</param>
/// <param name="ContractId">Deterministic 64-bit contract identifier.</param>
/// <param name="Types">Closed DAG of pure-data type descriptors.</param>
/// <param name="Methods">Methods exposed by the contract.</param>
/// <param name="Namespace">Logical contract namespace, or empty for the global namespace.</param>
/// <param name="AssemblyName">Original logical assembly name used in the generated manifest identity.</param>
public sealed record SharpLinkContractSchema(
    string ContractName,
    string Version,
    long ContractId,
    IReadOnlyList<SchemaTypeDescriptor> Types,
    IReadOnlyList<SchemaMethodDescriptor> Methods,
    string Namespace = "",
    string AssemblyName = "")
{
    /// <summary>The publishing manifest's exact RPC identity, or zero for an offline description.</summary>
    public RpcHash128 AssemblyHash { get; init; }

    /// <summary>Optional enum declarations for source generation, absent on legacy schemas.</summary>
    public IReadOnlyList<SchemaEnumDescriptor>? Enums { get; init; }
}

/// <summary>A closed enum declaration with a type table index and named integral constants.</summary>
public readonly record struct SchemaEnumDescriptor(int TypeIndex, IReadOnlyList<SchemaEnumMember> Members);

/// <summary>A logical enum member and its canonical decimal value, including the full unsigned 64-bit range.</summary>
public readonly record struct SchemaEnumMember(string Name, string Value);

/// <summary>Resource bounds for untrusted schemas. Settings may tighten the defaults but cannot exceed them.</summary>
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
