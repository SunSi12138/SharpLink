using System.Text.Json;
using SharpLink.Schema;
using K = SharpLink.Schema.SchemaTypeKind;

namespace SharpLink.UnitTests.Protocol;

public sealed class ImmutableArraySchemaTests
{
    private const string Prefix = "System.Collections.Immutable.ImmutableArray<";
    private const string Marker = """{"$default":true}""";
    private static readonly SharpLinkContractSchema Schema = new("Arrays", "", 1,
    [
        new("int", K.Int32),
        new(Prefix + "int>", K.Array, ElementTypeIndex: 0),
        new(Prefix + "byte>", K.Bytes),
        new("string", K.GeneratedString),
        new(Prefix + "string?>", K.GeneratedArray, ElementTypeIndex: 3, ElementNullable: true),
        new(Prefix + "int>?", K.GeneratedNullable, ElementTypeIndex: 1),
        new(Prefix + "int>[]", K.GeneratedArray, ElementTypeIndex: 1),
        new("int[]", K.Array, ElementTypeIndex: 0),
        new("byte[]", K.Bytes),
        new(Prefix + "int>", K.Bytes),
        new(Prefix + "string>", K.Array, ElementTypeIndex: 0),
        new("Args", K.Arguments, Fields: [new(0, "values", 7)]),
        new(Prefix + "int>", K.GeneratedString)
    ], []);

    [Test]
    public void LegacyImmutableArraysRemainReadableButFailStrictProfileChecks()
    {
        var legacy = new SharpLinkContractSchema("Arrays", "", 1,
        [
            new("int", K.Int32),
            new(Prefix + "int>", K.Array, ElementTypeIndex: 0),
            new(Prefix + "byte>", K.Bytes),
            new("Envelope", K.Struct, Fields: [new(0, "values", 1)]),
            new("int[]", K.Array, ElementTypeIndex: 0),
            new("byte[]", K.Bytes)
        ],
        [
            new("Nested", 1, 1, -1, 3),
            new("Bytes", 2, 2, -1, 2),
            new("Numbers", 3, 3, -1, 4),
            new("Data", 4, 4, -1, 5)
        ]);
        var schema = SharpLinkSchemaCodec.Decode(SharpLinkSchemaCodec.Encode(legacy));
        Reject(() => SharpLinkPortableWireProfile.Validate(schema), SharpLinkErrorCode.Unimplemented);
        Reject(() => SharpLinkPortableWireProfile.ValidateMethod(schema, 1), SharpLinkErrorCode.Unimplemented);
        Reject(() => SharpLinkPortableWireProfile.ValidateMethod(schema, 2), SharpLinkErrorCode.Unimplemented);
        SharpLinkPortableWireProfile.ValidateMethod(schema, 3);
        SharpLinkPortableWireProfile.ValidateMethod(schema, 4);
    }

    [Test]
    public void DefaultArrayKeepsTheOriginalCountIncludingInsideNullableAndNestedValues()
    {
        RoundTrip(1, Marker, [255, 255, 255, 255]);
        RoundTrip(1, "[]", [0, 0, 0, 0]);
        RoundTrip(2, Marker, [255, 255, 255, 255]);
        RoundTrip(2, "\"\"", [0, 0, 0, 0]);
        RoundTrip(4, Marker, [0]);
        RoundTrip(4, "[]", [1]);
        RoundTrip(5, "null", [0]);
        RoundTrip(5, Marker, [1, 255, 255, 255, 255]);
        RoundTrip(5, "[]", [1, 0, 0, 0, 0]);
        RoundTrip(6, "[" + Marker + "]", [2, 4, 0, 0, 0, 255, 255, 255, 255]);
    }

    [Test]
    public void DefaultMarkerCannotBypassShapeDepthOrOrdinaryArrayNullability()
    {
        foreach (var index in new[] { 1, 2, 4 })
        {
            foreach (var invalid in new[]
                     {
                         "null", "{}", """{"$default":false}""", """{"$default":1}""", """{"$default":"true"}""",
                         """{"$default":true,"extra":0}""", """{"$default":true,"$default":true}""",
                         """{"other":true}""", Marker + " []"
                     })
                Reject(() => Encode(index, invalid));
        }
        foreach (var index in new[] { 6, 7, 8, 9, 10, 12 })
            Reject(() => Encode(index, Marker));
        Reject(() => Encode(6, "[" + Marker + "]", maxDepth: 1));
        Reject(() => Encode(11, "[null]"));
        Reject(() => Decode(11, [255, 255, 255, 255]), SharpLinkErrorCode.ProtocolViolation);
        Reject(() => Decode(1, [255, 255, 255, 255, 0]), SharpLinkErrorCode.ProtocolViolation);
        Reject(() => Decode(1, [254, 255, 255, 255]), SharpLinkErrorCode.ProtocolViolation);
    }

    private static void RoundTrip(int index, string json, byte[] wire)
    {
        if (!Encode(index, json).AsSpan().SequenceEqual(wire) || Decode(index, wire) != json)
            throw new InvalidOperationException($"Unexpected wire or JSON for type {index} and {json}.");
    }

    private static byte[] Encode(int index, string json, int maxDepth = 32)
    {
        var output = new ArrayBufferWriter<byte>();
        StreamingJsonSharpPackTranscoder.TranscodeJsonToBinary(
            System.Text.Encoding.UTF8.GetBytes(json), Schema, index, output, maxDepth);
        return output.WrittenSpan.ToArray();
    }

    private static string Decode(int index, byte[] wire)
    {
        var output = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(output))
            StreamingJsonSharpPackTranscoder.TranscodeBinaryToJson(wire, Schema, index, writer);
        return System.Text.Encoding.UTF8.GetString(output.WrittenSpan);
    }

    private static void Reject(Action action, SharpLinkErrorCode code = SharpLinkErrorCode.InvalidArgument)
    {
        try { action(); }
        catch (SharpLinkException ex) when (ex.Code == code) { return; }
        throw new InvalidOperationException($"Expected {code}.");
    }
}
