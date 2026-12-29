using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using SharpLink.Schema;
using SharpLink.UnitTests.Runtime;
using K = SharpLink.Abstractions.SchemaTypeKind;

namespace SharpLink.UnitTests.Protocol;

public class PortableSchemaVectorTests
{
    private const string Resource = "SharpLink.UnitTests.Protocol.Vectors.schema-v3.json";

    // Keep the typed declaration independent of the JSON reader and its numeric enum mappings.
    private static readonly SharpLinkContractSchema Contract = new(
        "IPortable", "1", -9007199254740993L,
        [
            new("bool", K.Bool),
            new("int32", K.Int32),
            new("int64", K.Int64),
            new("float64", K.Float64),
            new("string", K.String),
            new("bytes", K.Bytes),
            new("Label", K.Struct, Fields: [new(0, "Value", 4, IsNullable: true)]),
            new("Numbers", K.Array, ElementTypeIndex: 1),
            new("OptionalNumber", K.Nullable, ElementTypeIndex: 1),
            new("LookupArgs", K.Arguments, Fields:
            [
                new(0, "label", 6, IsLengthDelimited: true),
                new(1, "weight", 1)
            ]),
            new("int8", K.Int8),
            new("uint8", K.UInt8),
            new("int16", K.Int16),
            new("uint16", K.UInt16),
            new("uint32", K.UInt32),
            new("uint64", K.UInt64),
            new("float32", K.Float32),
            new("Status", K.Enum, ElementTypeIndex: 12),
            new("Tags", K.Map, ElementTypeIndex: 4, KeyTypeIndex: 4),
            new("timestamp", K.Timestamp),
            new("uuid", K.Uuid)
        ],
        [
            new("Lookup", -7, ulong.MaxValue, 9, 6, IsIdempotent: true, ResponseNullable: true),
            new("Reset", 8, 42, -1, -1, IsOneWay: true, Kind: SchemaMethodKind.OneWay),
            new("Sum", 9, 43, -1, 2, Kind: SchemaMethodKind.ClientStream, StreamParameterName: "items",
                Streams: [new(0, "items", 1)], HasCancellationToken: true)
        ],
        Namespace: "Examples");

    [Test]
    public void PortableValidationChecksNestedTypesAndStreamItemsWithoutTrustingAnnotations()
    {
        SharpLinkPortableWireProfile.Validate(Contract);
        var types = new List<SchemaTypeDescriptor>(Contract.Types);
        var mixed = Contract with { Types = types };
        types[4] = new("extension", K.GeneratedString); // Legacy isPortable defaults to true.
        types[18] = new("unused", K.Bool);
        Reject(() => SharpLinkPortableWireProfile.Validate(mixed));
        Reject(() => SharpLinkPortableWireProfile.ValidateMethod(mixed, -7));
        SharpLinkPortableWireProfile.ValidateMethod(mixed, 9);

        types[4] = Contract.Types[4];
        types[1] = new("nonportable", K.Int32, IsPortable: false);
        // A false portable claim by a parent invalidates the entire schema, even
        // for a method with no payload. Then exercise a valid mixed catalog.
        Reject(() => SharpLinkPortableWireProfile.ValidateMethod(mixed, 8), SharpLinkErrorCode.ProtocolViolation);
        for (var index = 7; index <= 9; index++)
            types[index] = types[index] with { IsPortable = false };
        Reject(() => SharpLinkPortableWireProfile.ValidateMethod(mixed, 9));
        SharpLinkPortableWireProfile.ValidateMethod(mixed, 8);

        types[1] = Contract.Types[1];
        for (var index = 7; index <= 9; index++)
            types[index] = Contract.Types[index];
        types[2] = new("DateTime", K.DotNetDateTime, IsPortable: false);
        Reject(() => SharpLinkPortableWireProfile.ValidateMethod(mixed, 9));
        types[2] = new("bad index", K.Array, ElementTypeIndex: 1000);
        Reject(() => SharpLinkPortableWireProfile.ValidateMethod(mixed, 8), SharpLinkErrorCode.ProtocolViolation);
        Reject(() => SharpLinkPortableWireProfile.ValidateMethod(Contract, -1), SharpLinkErrorCode.NotFound);

        static void Reject(Action validate, SharpLinkErrorCode expected = SharpLinkErrorCode.Unimplemented)
        {
            try { validate(); }
            catch (SharpLinkException error) when (error.Code == expected) { return; }
            throw new InvalidOperationException($"Expected {expected}.");
        }
    }

    [Test]
    public void PortableDocumentMatchesTypedContractAndCanonicalUtf8()
    {
        using var file = Load();
        var schema = file.RootElement.GetProperty("schema");
        var decoded = SharpLinkSchemaCodec.Decode(Encoding.UTF8.GetBytes(schema.GetRawText()));
        var compact = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(compact))
            schema.WriteTo(writer);

        CheckBytes("typed contract", compact.WrittenSpan, SharpLinkSchemaCodec.Encode(Contract));
        CheckBytes("decoded contract", compact.WrittenSpan, SharpLinkSchemaCodec.Encode(decoded));
    }

    [Test]
    public void PortableValuesMatchTranscoderAndIndependentCodecsInBothDirections()
    {
        using var file = Load();
        var root = file.RootElement;
        var schema = SharpLinkSchemaCodec.Decode(Encoding.UTF8.GetBytes(root.GetProperty("schema").GetRawText()));
        var names = new HashSet<string>(StringComparer.Ordinal);
        var covered = new HashSet<int>();

        foreach (var vector in root.GetProperty("vectors").EnumerateArray())
        {
            var name = vector.GetProperty("name").GetString()!;
            var index = vector.GetProperty("typeIndex").GetInt32();
            var value = vector.GetProperty("value");
            var bytes = Convert.FromHexString(vector.GetProperty("hex").GetString()!);
            Ensure(names.Add(name), $"Duplicate vector {name}");
            covered.Add(index);

            var encoded = new ArrayBufferWriter<byte>();
            StreamingJsonSharpPackTranscoder.TranscodeJsonToBinary(
                Encoding.UTF8.GetBytes(value.GetRawText()), schema, index, encoded);
            CheckBytes($"{name} schema", bytes, encoded.WrittenSpan);

            var decoded = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(decoded))
                StreamingJsonSharpPackTranscoder.TranscodeBinaryToJson(bytes, schema, index, writer);
            using var actual = JsonDocument.Parse(decoded.WrittenMemory);
            Ensure(JsonElement.DeepEquals(value, actual.RootElement), $"{name} decoded to {actual.RootElement}");

            CheckNative(name, schema.Types[index].Kind, value, bytes);
        }

        Ensure(covered.Count == Contract.Types.Count && names.Count == 31, "Incomplete portable vector set");
    }

    private enum Status : short { Failed = -1 }

    private static void CheckNative(string name, K kind, JsonElement value, byte[] bytes)
    {
        switch (kind)
        {
            case K.Bool: CheckSharpPack<bool>(); break;
            case K.Int8: CheckSharpPack<sbyte>(); break;
            case K.UInt8: CheckSharpPack<byte>(); break;
            case K.Int16: CheckSharpPack<short>(); break;
            case K.UInt16: CheckSharpPack<ushort>(); break;
            case K.Int32: CheckSharpPack<int>(); break;
            case K.UInt32: CheckSharpPack<uint>(); break;
            case K.Int64: CheckSharpPack<long>(); break;
            case K.UInt64: CheckSharpPack<ulong>(); break;
            case K.Float32: CheckSharpPack<float>(); break;
            case K.Float64: CheckSharpPack<double>(); break;
            case K.String: CheckSharpPack<string?>(); break;
            case K.Bytes: CheckSharpPack<byte[]?>(); break;
            case K.Struct: CheckSharpPack<SharpGoldenChild?>(); break;
            case K.Array: CheckSharpPack<int[]?>(); break;
            case K.Nullable: CheckSharpPack<int?>(); break;
            case K.Enum: CheckSharpPack<Status>(); break;
            case K.Map: CheckSharpPack<Dictionary<string, string>>(); break;
            case K.Arguments: CheckArguments(value, bytes); break;

            // Portable timestamps and UUIDs have different layouts from raw CLR DateTime and Guid.
            case K.Timestamp:
                var utc = value.GetDateTime();
                Ensure(utc.Kind == DateTimeKind.Utc, name);
                Span<byte> ticks = stackalloc byte[8];
                BinaryPrimitives.WriteInt64LittleEndian(ticks, utc.Ticks);
                CheckBytes(name, bytes, ticks);
                Ensure(new DateTime(BinaryPrimitives.ReadInt64LittleEndian(bytes), DateTimeKind.Utc) == utc, name);
                break;
            case K.Uuid:
                CheckBytes(name, bytes, value.GetGuid().ToByteArray(bigEndian: true));
                Ensure(new Guid(bytes, bigEndian: true) == value.GetGuid(), name);
                break;
            default:
                throw new InvalidOperationException($"Unverified portable type {kind}");
        }

        void CheckSharpPack<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] T>()
        {
            var codec = SharpPackRpcCodec.Create<T>(new());
            var buffer = new ArrayBufferWriter<byte>();
            var input = value.Deserialize<T>()!;
            codec.Serialize(in input, buffer);
            CheckBytes($"{name} SharpPack", bytes, buffer.WrittenSpan);

            var output = codec.Deserialize(new ReadOnlySequence<byte>(bytes));
            Ensure(JsonElement.DeepEquals(value, JsonSerializer.SerializeToElement(output)), $"{name} SharpPack decode");
        }
    }

    private static void CheckArguments(JsonElement value, byte[] bytes)
    {
        // Inline arguments precede framed arguments even when the declared order is reversed.
        var label = value.GetProperty("label").Deserialize<SharpGoldenChild>()!;
        var weight = value.GetProperty("weight").GetInt32();
        var codec = SharpPackRpcCodec.Create<SharpGoldenChild>(new());
        var payload = new ArrayBufferWriter<byte>();
        codec.Serialize(label, payload);
        var expected = new byte[8 + payload.WrittenCount];
        BinaryPrimitives.WriteInt32LittleEndian(expected, weight);
        BinaryPrimitives.WriteInt32LittleEndian(expected.AsSpan(4), payload.WrittenCount);
        payload.WrittenSpan.CopyTo(expected.AsSpan(8));
        CheckBytes("Lookup arguments", bytes, expected);

        var length = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(4));
        var actual = codec.Deserialize(new ReadOnlySequence<byte>(bytes, 8, length));
        Ensure(BinaryPrimitives.ReadInt32LittleEndian(bytes) == weight && actual?.Value == label.Value, "Lookup decode");
    }

    private static JsonDocument Load()
    {
        using var input = typeof(PortableSchemaVectorTests).Assembly.GetManifestResourceStream(Resource)
            ?? throw new InvalidOperationException($"Missing embedded {Resource}");
        var file = JsonDocument.Parse(input, new JsonDocumentOptions { AllowDuplicateProperties = false });
        Ensure(file.RootElement.GetProperty("format").GetString() == "sharplink.portable.schema.v3" &&
            file.RootElement.GetProperty("protocolVersion").GetInt32() == 3, "Unexpected vector format");
        return file;
    }

    private static void CheckBytes(string name, ReadOnlySpan<byte> expected, ReadOnlySpan<byte> actual)
        => Ensure(expected.SequenceEqual(actual),
            $"{name} expected {Convert.ToHexString(expected)}, got {Convert.ToHexString(actual)}");

    private static void Ensure(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
