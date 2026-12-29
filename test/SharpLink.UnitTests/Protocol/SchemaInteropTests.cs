using System.Linq;
using System.Text.Json;
using SharpLink.Schema;
using SharpLink.UnitTests.Runtime;
using K = SharpLink.Abstractions.SchemaTypeKind;

namespace SharpLink.UnitTests.Protocol;

public class SchemaInteropTests
{
    private static readonly SharpLinkContractSchema Contract = new(
        "Inventory", "4", long.MinValue,
        [
            new("int", K.Int32),                                                     // 0
            new("string", K.String),                                                // 1
            new("int?", K.Nullable, ElementTypeIndex: 0),                            // 2
            new("int[]", K.Array, ElementTypeIndex: 0),                             // 3
            new("Tags", K.Map, ElementTypeIndex: 1, KeyTypeIndex: 1),                // 4
            new("SharpGoldenChild", K.Struct, Fields: [new(0, "Value", 1, IsNullable: true)]),
            new("SharpGoldenPayload", K.Struct, Fields:
            [
                new(0, "Id", 0), new(1, "Name", 1, IsNullable: true), new(2, "Optional", 2),
                new(3, "Values", 3, IsNullable: true), new(4, "Tags", 4, IsNullable: true),
                new(5, "Child", 5, IsNullable: true)
            ]),
            new("children", K.Array, ElementTypeIndex: 5, ElementNullable: true),    // 7
            new("text", K.GeneratedString),                                         // 8
            new("EchoArgs", K.Arguments, Fields:
            [
                new(0, "text", 8, IsLengthDelimited: true), new(1, "weight", 0),
                new(2, "child", 5, IsLengthDelimited: true)
            ]),
            new("Record", K.GeneratedClass, Fields:
            [
                new(0, "Id", 0, 1), new(1, "Name", 8, 32, IsNullable: true), new(2, "Optional", 11, 33)
            ]),
            new("nullableInt32", K.BuiltInNullable, ElementTypeIndex: 0),            // 11
            new("double", K.Float64),
            new("double?", K.Nullable, ElementTypeIndex: 12),
            new("strings", K.GeneratedArray, ElementTypeIndex: 8, ElementNullable: true),
            new("bool", K.Bool),
            new("nullableBool", K.BuiltInNullable, ElementTypeIndex: 15)
        ],
        [
            new("Echo", long.MaxValue, ulong.MaxValue, 9, 5, IsIdempotent: true),
            new("Import", -2, 7, -1, 6, Kind: SchemaMethodKind.ClientStream, StreamParameterName: "source",
                Streams: [new(0, "source", 7)], ResponseNullable: true)
        ],
        Namespace: "Warehouse");

    [Test]
    public void SharpPackObjectsAndCollectionsShouldInteroperateWithRealCodec()
    {
        Check(SharpPackRpcCodec.Create<SharpGoldenChild>(new()), 5,
            new SharpGoldenChild { Value = "nested" }, """{"Value":"nested"}"""u8);
        Check(SharpPackRpcCodec.Create<SharpGoldenChild[]>(new()), 7,
            [new() { Value = "🍎" }, new() { Value = "" }, new() { Value = null }, null!],
            """[{"Value":"🍎"},{"Value":""},{"Value":null},null]"""u8);
        var codec = SharpPackRpcCodec.Create<SharpGoldenPayload>(new());
        Check(codec, 6, new SharpGoldenPayload
        {
            Id = 42,
            Name = "SharpLink-中文",
            Optional = 7,
            Values = [1, 2, 3],
            Tags = new() { ["lang"] = "中文" },
            Child = new() { Value = "nested" }
        }, """{"Name":"SharpLink-中文","Tags":{"lang":"中文"},"Child":{"Value":"nested"},"Id":42,"Optional":7,"Values":[1,2,3]}"""u8);
        Check(codec, 6, new SharpGoldenPayload { Values = [], Tags = [], Child = new() },
            """{"Id":0,"Name":null,"Optional":null,"Values":[],"Tags":{},"Child":{"Value":null}}"""u8);
        Check(codec, 6, null!, "null"u8);
    }

    [Test]
    public void NullableScalarShouldUseItsActualCodecLayout()
    {
        var codec = SharpPackRpcCodec.Create<double?>(new());
        Check(codec, 13, 12.5, "12.5"u8);
        Check(codec, 13, null, "null"u8);
        Check(NullableInt32Codec.Instance, 11, 7, "7"u8);
        Check(NullableInt32Codec.Instance, 11, null, "null"u8);
        Check(NullableBoolCodec.Instance, 16, true, "true"u8);
        Check(NullableBoolCodec.Instance, 16, false, "false"u8);
        Check(NullableBoolCodec.Instance, 16, null, "null"u8);
    }

    [Test]
    public void RpcArgumentsShouldGroupInlineFieldsBeforeLengthDelimitedValues()
    {
        var expected = new ArrayBufferWriter<byte>();
        var name = new ArrayBufferWriter<byte>();
        var child = new ArrayBufferWriter<byte>();
        StringCodec.Instance.Serialize("汉", name);
        SharpPackRpcCodec.Create<SharpGoldenChild>(new()).Serialize(new SharpGoldenChild { Value = "nested" }, child);
        Int32Codec.Instance.Serialize(42, expected);
        Int32Codec.Instance.Serialize(name.WrittenCount, expected);
        expected.Write(name.WrittenSpan);
        Int32Codec.Instance.Serialize(child.WrittenCount, expected);
        expected.Write(child.WrittenSpan);

        var json = """{"text":"汉","weight":42,"child":{"Value":"nested"}}"""u8;
        CheckBytes(9, json, expected.WrittenSpan);
        CheckBytes(9, """["汉",42,["nested"]]"""u8, expected.WrittenSpan);
        CheckJson(9, expected.WrittenSpan, json);
    }

    [Test]
    public void TaggedDtoAndGeneratedArrayShouldUseGeneratedWireHelpers()
    {
        var dto = new ArrayBufferWriter<byte>();
        RpcGeneratedCodecWire.WritePresence(dto, true);
        RpcGeneratedCodecWire.WriteFieldKey(dto, 1, RpcGeneratedWireType.Fixed4);
        RpcGeneratedCodecWire.WriteUnmanaged(dto, 7);
        RpcGeneratedCodecWire.WriteFieldKey(dto, 32, RpcGeneratedWireType.LengthDelimited);
        RpcGeneratedCodecWire.WriteString(dto, "中文");
        RpcGeneratedCodecWire.WriteFieldKey(dto, 33, RpcGeneratedWireType.Null);
        RpcGeneratedCodecWire.WriteObjectEnd(dto);
        var json = """{"Optional":null,"Name":"中文","Id":7}"""u8;
        CheckBytes(10, json, dto.WrittenSpan);
        CheckJson(10, dto.WrittenSpan, json);

        var items = new ArrayBufferWriter<byte>();
        RpcGeneratedCodecWire.WriteCollectionCount(items, 3, false);
        foreach (var value in new string?[] { "🍎", null, "" })
        {
            var item = new ArrayBufferWriter<byte>();
            StringCodec.Instance.Serialize(value, item);
            Int32Codec.Instance.Serialize(item.WrittenCount, items);
            items.Write(item.WrittenSpan);
        }
        CheckBytes(14, """["🍎",null,""]"""u8, items.WrittenSpan);
        CheckJson(14, items.WrittenSpan, """["🍎",null,""]"""u8);
    }

    [Test]
    public void ContractIrShouldPreserveReferencesAndRejectIncompleteOrInconsistentSchemas()
    {
        var json = SharpLinkSchemaCodec.Encode(Contract);
        var copy = SharpLinkSchemaCodec.Decode(json);
        Ensure(copy.Namespace == Contract.Namespace && copy.ContractId == Contract.ContractId &&
            copy.Methods[0].SignatureHash == ulong.MaxValue && copy.Methods[1].Streams![0].TypeIndex == 7 &&
            copy.Types[9].Fields![2].IsLengthDelimited && copy.Types[10].Fields![1].FieldId == 32 &&
            json.AsSpan().SequenceEqual(SharpLinkSchemaCodec.Encode(copy)), "contract schema roundtrip");
        var options = new SharpLinkSchemaValidationOptions { MaxSchemaBytes = json.Length - 1 };
        Reject(() => SharpLinkSchemaCodec.Decode(json, options), SharpLinkErrorCode.ResourceExhausted);
        Reject(() => SharpLinkSchemaValidator.Validate(Contract, options, serializedByteLength: 1), SharpLinkErrorCode.ResourceExhausted);
        Reject(() => SharpLinkSchemaCodec.Decode(json.AsSpan(0, json.Length - 1)));
        Reject(() => SharpLinkSchemaCodec.Decode("""{"contractName":"a","version":"","contractId":1,"types":[],"methods":[],"methods":[]}"""u8));
        Reject(() => SharpLinkSchemaCodec.Decode("""{"contractName":"a","version":"","contractId":1,"types":[{"name":"T","kind":255}],"methods":[]}"""u8));
        Reject(() => SharpLinkSchemaCodec.Encode(Contract with { Methods = [Contract.Methods[0], Contract.Methods[0] with { Name = "Other" }] }));
        Reject(() => SharpLinkSchemaCodec.Encode(Contract with { Methods = [Contract.Methods[0] with { IsOneWay = true }] }));
        Reject(() => SharpLinkSchemaCodec.Encode(Contract with { Methods = [Contract.Methods[1] with { StreamParameterName = "other" }] }));
        Reject(() => SharpLinkSchemaCodec.Encode(Contract with { Methods = [Contract.Methods[0] with { ResponseTypeIndex = 9 }] }));
        Reject(() => SharpLinkSchemaCodec.Encode(Contract with { Types = [new("Bad", K.Array, ElementTypeIndex: -1)], Methods = [] }));
        Reject(() => SharpLinkSchemaCodec.Encode(Contract with { Types = [new("Bad", K.Array, ElementTypeIndex: 0)], Methods = [] }));
    }

    [Test]
    public void EnumDeclarationsRequireCanonicalRangeCheckedValuesAndDistinctNames()
    {
        var schema = Contract with
        {
            Types = [new("sbyte", K.Int8), new("State", K.Enum, ElementTypeIndex: 0)],
            Methods = [],
            Enums = [new(1, [new("Pending", "-128"), new("Ready", "127"), new("Alias", "127")])]
        };
        var copy = SharpLinkSchemaCodec.Decode(SharpLinkSchemaCodec.Encode(schema));
        Ensure(copy.Enums!.Single().Members.SequenceEqual(schema.Enums!.Single().Members), "enum values lost");
        foreach (var bad in new[] { "128", "-129", "+1", "-0", "01", "1.0", "1,\n#error invalid" })
            Reject(() => SharpLinkSchemaCodec.Encode(schema with { Enums = [new(1, [new("Value", bad)])] }));
        Reject(() => SharpLinkSchemaCodec.Encode(schema with { Enums = [new(0, [])] }));
        Reject(() => SharpLinkSchemaCodec.Encode(schema with { Enums = [new(1, []), new(1, [])] }));
        Reject(() => SharpLinkSchemaCodec.Encode(schema with { Enums = [new(1, [new("A", "1"), new("A", "2")])] }));
    }

    [Test]
    public void PortableDeclarationsAndInvocationShapesMustCloseOverAllReferences()
    {
        var dotnet = new SchemaTypeDescriptor("guid", K.DotNetGuid, IsPortable: false);
        foreach (var enclosing in new SchemaTypeDescriptor[]
        {
            new("items", K.Array, ElementTypeIndex: 0),
            new("optional", K.Nullable, ElementTypeIndex: 0),
            new("customer", K.Struct, Fields: [new(0, "Id", 0)]),
            new("parameters", K.Arguments, Fields: [new(0, "id", 0)])
        })
            Reject(() => SharpLinkSchemaCodec.Encode(Contract with { Types = [dotnet, enclosing], Methods = [] }));
        Reject(() => SharpLinkSchemaCodec.Encode(Contract with
        {
            Methods = [new("Empty", 1, 2, -1, -1, Kind: SchemaMethodKind.ServerStream)]
        }));
        Reject(() => SharpLinkSchemaCodec.Encode(Contract with
        {
            Methods = [new("Empty", 1, 2, -1, -1, ResponseNullable: true)]
        }));
    }

    [Test]
    public void SchemaHardLimitsAreInclusiveEvenWithPermissiveCallerSettings()
    {
        var loose = new SharpLinkSchemaValidationOptions
        {
            MaxSchemaBytes = int.MaxValue,
            MaxTypes = int.MaxValue,
            MaxMethods = int.MaxValue,
            MaxNestingDepth = int.MaxValue
        };
        var types = Enumerable.Range(0, 512).Select(i => new SchemaTypeDescriptor("value" + i, K.Int32)).ToArray();
        for (var i = 1; i < 32; i++) types[i] = new("array" + i, K.Array, ElementTypeIndex: i - 1);
        var methods = Enumerable.Range(1, 256).Select(i => new SchemaMethodDescriptor("M" + i, i, 1, -1, 0)).ToArray();
        var schema = Contract with { Types = types, Methods = methods };
        var bytes = SharpLinkSchemaCodec.Encode(schema, loose);
        Array.Resize(ref bytes, 256 * 1024);
        for (var i = bytes.Length - 1; i >= 0 && bytes[i] == 0; i--) bytes[i] = (byte)' ';
        var decoded = SharpLinkSchemaCodec.Decode(bytes, loose);
        Ensure(decoded.Methods.Count == 256 && decoded.Types.Count == 512, "lost schema declarations");
        Reject(() => SharpLinkSchemaCodec.Decode(new byte[bytes.Length + 1], loose), SharpLinkErrorCode.ResourceExhausted);
        Reject(() => SharpLinkSchemaCodec.Encode(schema with { Methods = [.. methods, methods[0]] }, loose),
            SharpLinkErrorCode.ResourceExhausted);
        Reject(() => SharpLinkSchemaCodec.Encode(schema with { Types = [.. types, types[0]] }, loose),
            SharpLinkErrorCode.ResourceExhausted);
        types[32] = new("array32", K.Array, ElementTypeIndex: 31);
        Reject(() => SharpLinkSchemaCodec.Encode(schema, loose), SharpLinkErrorCode.ResourceExhausted);
    }

    [Test]
    public void TranscoderShouldRejectMismatchedJsonAndWireValues()
    {
        Reject(() => Encode(5, """{"Value":"a","Value":"b"}"""u8), SharpLinkErrorCode.InvalidArgument);
        Reject(() => Encode(5, """{"Value":"a"} []"""u8), SharpLinkErrorCode.InvalidArgument);
        Reject(() => Encode(0, "null"u8), SharpLinkErrorCode.InvalidArgument);
        Reject(() => Encode(100, "1"u8));
        Reject(() => Decode(5, [0]));
        Reject(() => Decode(1, [254, 255, 255, 255, 2, 0, 0, 0, 65]));
        Reject(() => Decode(2, [3, 0, 0, 0, 0, 0, 0, 0]));
        Reject(() => Decode(3, [254, 255, 255, 255]));
        Reject(() => Decode(0, [1, 0, 0, 0, 0]));
        Reject(() => Decode(11, [0, 1, 0, 0, 0]));
        Reject(() => Decode(16, [2]));
        // A non-null string in a map and a framed non-null argument must also be checked on receive.
        Reject(() => Decode(4, [1, 0, 0, 0, 0, 0, 0, 0, 255, 255, 255, 255]));
        Reject(() => Decode(9, [1, 0, 0, 0, 4, 0, 0, 0, 255, 255, 255, 255, 5, 0, 0, 0, 1, 0, 0, 0, 0]));
    }

    private static void Check<T>(IRpcCodec<T> codec, int index, T value, ReadOnlySpan<byte> json)
    {
        var expected = new ArrayBufferWriter<byte>();
        codec.Serialize(in value, expected);
        CheckJson(index, expected.WrittenSpan, json);
        var actual = CheckBytes(index, json, expected.WrittenSpan);
        var decoded = codec.Deserialize(new ReadOnlySequence<byte>(actual));
        var reencoded = new ArrayBufferWriter<byte>();
        codec.Serialize(decoded!, reencoded);
        Ensure(expected.WrittenSpan.SequenceEqual(reencoded.WrittenSpan), "codec re-serialization should preserve bytes");
    }

    private static byte[] CheckBytes(int index, ReadOnlySpan<byte> json, ReadOnlySpan<byte> expected)
    {
        var actual = Encode(index, json);
        Ensure(expected.SequenceEqual(actual), $"type {index} expected {Convert.ToHexString(expected)}, actual {Convert.ToHexString(actual)}");
        return actual;
    }

    private static void CheckJson(int index, ReadOnlySpan<byte> bytes, ReadOnlySpan<byte> expected)
    {
        using var json = JsonDocument.Parse(Decode(index, bytes));
        using var original = JsonDocument.Parse(expected.ToArray());
        Ensure(JsonElement.DeepEquals(original.RootElement, json.RootElement), $"Unexpected JSON for type {index}: {json.RootElement}");
    }

    private static byte[] Encode(int index, ReadOnlySpan<byte> json)
    {
        var output = new ArrayBufferWriter<byte>();
        StreamingJsonSharpPackTranscoder.TranscodeJsonToBinary(json, Contract, index, output);
        return output.WrittenSpan.ToArray();
    }

    private static byte[] Decode(int index, ReadOnlySpan<byte> bytes)
    {
        var output = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(output))
            StreamingJsonSharpPackTranscoder.TranscodeBinaryToJson(bytes, Contract, index, writer);
        return output.WrittenSpan.ToArray();
    }

    private static void Reject(Action action, SharpLinkErrorCode code = SharpLinkErrorCode.ProtocolViolation)
    {
        try { action(); }
        catch (SharpLinkException ex) when (ex.Code == code) { return; }
        throw new InvalidOperationException($"Expected {code}.");
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
