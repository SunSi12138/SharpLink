namespace SharpLink.Schema;

/// <summary>Language-neutral wire type classification for pure-data contract schemas (RFC-001 / RFC-003).</summary>
#if SHARPLINK_GENERATOR
internal enum SchemaTypeKind : byte
#else
public enum SchemaTypeKind : byte
#endif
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
