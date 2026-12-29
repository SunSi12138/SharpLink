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
    /// <summary>SharpPack string, with UTF-8 byte count and UTF-16 character count.</summary>
    String = 5,
    /// <summary>Length-prefixed opaque byte sequence.</summary>
    Bytes = 6,
    /// <summary>SharpPack object with a one-byte field count followed by ordered fields.</summary>
    Struct = 7,
    /// <summary>Length-prefixed homogeneous array referencing an element type index.</summary>
    Array = 8,
    /// <summary>SharpPack nullable scalar with aligned presence and payload.</summary>
    Nullable = 9,
    /// <summary>Logical RPC parameter vector, with no object header.</summary>
    Arguments = 10,
    /// <summary>Signed eight-bit integer.</summary>
    Int8 = 11,
    /// <summary>Unsigned eight-bit integer.</summary>
    UInt8 = 12,
    /// <summary>Signed little-endian 16-bit integer.</summary>
    Int16 = 13,
    /// <summary>Unsigned little-endian 16-bit integer.</summary>
    UInt16 = 14,
    /// <summary>Unsigned little-endian 32-bit integer.</summary>
    UInt32 = 15,
    /// <summary>Unsigned little-endian 64-bit integer.</summary>
    UInt64 = 16,
    /// <summary>IEEE-754 little-endian single precision number.</summary>
    Float32 = 17,
    /// <summary>Enumeration encoded as its underlying integer.</summary>
    Enum = 18,
    /// <summary>SharpPack string-keyed map with a signed 32-bit count.</summary>
    Map = 19,
    /// <summary>UTC ticks since 0001-01-01, with no CLR kind bits.</summary>
    Timestamp = 20,
    /// <summary>RFC 4122 UUID in network byte order.</summary>
    Uuid = 21,
    /// <summary>Generated tagged value type with a terminating zero field key.</summary>
    GeneratedStruct = 22,
    /// <summary>Generated tagged reference type with an initial presence byte.</summary>
    GeneratedClass = 23,
    /// <summary>SharpLink UTF-16LE string prefixed by its byte length.</summary>
    GeneratedString = 24,
    /// <summary>Generated collection with a variable-length count and framed items.</summary>
    GeneratedArray = 25,
    /// <summary>Generated string-keyed dictionary with framed keys and values.</summary>
    GeneratedMap = 26,
    /// <summary>Generated presence marker and optional serialized payload.</summary>
    GeneratedNullable = 27,
    /// <summary>CLR date and time, including kind bits.</summary>
    DotNetDateTime = 28,
    /// <summary>CLR mixed-endian GUID representation.</summary>
    DotNetGuid = 29,
    /// <summary>Runtime nullable scalar. Booleans use a single 0/1/255 byte, others use presence and a fixed slot.</summary>
    BuiltInNullable = 30
}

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
    bool HasStreamResponse = false);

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
