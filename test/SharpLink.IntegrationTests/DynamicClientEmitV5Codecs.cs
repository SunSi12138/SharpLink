using System.Collections;
using System.Text;
using System.Text.Json;
using SharpLink.DynamicClient;
using SharpLink.DynamicClient.Emit;
using SharpLink.Schema;
using K = SharpLink.Schema.SchemaTypeKind;

namespace SharpLink.IntegrationTests;

public partial class IntegrationBehaviorTests
{
    [Test]
    public async Task StaticEmitAndInterpreterCountOuterAndInnerArrayEntries()
    {
        await using var client = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", 1)
            .UseRequestTimeout().BuildSchemaOnlyClient();
        var document = CachedSchema(SchemaManifest());
        var schema = SharpLinkSchemaCodec.Decode(document.Utf8Json.Span) with
        {
            Types = [new("int", K.Int32), new("int[]", K.Array, ElementTypeIndex: 0),
                new("int[][]", K.GeneratedArray, false, 1)],
            Enums = null,
            Methods = [new("Get", 100, 100, -1, 2)]
        };
        var view = SharpLinkDynamicClient.Create(client, document with { Utf8Json = SharpLinkSchemaCodec.Encode(schema) });
        using var emit = new SharpLinkEmitClient(view);
        using var context = new SharpLinkRuntimeContextBuilder().Build();
        var generated = context.Codecs.GetCodec<int[][]>();
        var emitted = emit.GetCodec(2);
        const int half = RpcGeneratedCodecWire.MaximumCollectionItems / 2;
        var bytes = GeneratedCollectionBudgetTests.Rows(half);
        var sequence = new ReadOnlySequence<byte>(bytes);
        GeneratedCollectionBudgetTests.ExpectExhausted(() => generated.Deserialize(sequence));
        GeneratedCollectionBudgetTests.ExpectExhausted(() => emitted.Deserialize(sequence));
        using var json = new Utf8JsonWriter(Stream.Null);
        GeneratedCollectionBudgetTests.ExpectExhausted(() =>
            StreamingJsonSharpPackTranscoder.TranscodeBinaryToJson(bytes, schema, 2, json));

        int[][] value = [new int[half], new int[half]];
        using var writer = new PooledByteBufferWriter();
        GeneratedCollectionBudgetTests.ExpectExhausted(() => generated.Serialize(value, writer));
        writer.Clear();
        GeneratedCollectionBudgetTests.ExpectExhausted(() => emitted.Serialize(value, writer));
        writer.Clear();
        var input = JsonSerializer.SerializeToUtf8Bytes(value);
        GeneratedCollectionBudgetTests.ExpectExhausted(() =>
            StreamingJsonSharpPackTranscoder.TranscodeJsonToBinary(input, schema, 2, writer));

        // The next value starts fresh in each backend and uses identical wire bytes.
        writer.Clear();
        StreamingJsonSharpPackTranscoder.TranscodeJsonToBinary("[[7],[]]"u8, schema, 2, writer);
        var expected = writer.WrittenSpan.ToArray();
        sequence = new ReadOnlySequence<byte>(expected);
        writer.Clear();
        emitted.Serialize(generated.Deserialize(sequence), writer);
        Ensure(writer.WrittenSpan.SequenceEqual(expected), "generated to Emit after a rejected value");
        writer.Clear();
        generated.Serialize((int[][])emitted.Deserialize(sequence)!, writer);
        Ensure(writer.WrittenSpan.SequenceEqual(expected), "Emit to generated after a rejected value");
    }

    [Test]
    public async Task EmitV5MatchesNullableMapAndClrScalarVectors()
    {
        await using var client = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", 1)
            .UseRequestTimeout().BuildSchemaOnlyClient();
        var document = CachedSchema(SchemaManifest());
        var original = SharpLinkSchemaCodec.Decode(document.Utf8Json.Span);
        SchemaTypeDescriptor[] types =
        [
            new("int", K.Int32),                                                         // 0
            new("int?", K.Nullable, ElementTypeIndex: 0),
            new("bool", K.Bool),
            new("bool?", K.BuiltInNullable, false, 2),
            new("string", K.String),
            new("stock", K.Map, ElementTypeIndex: 1, KeyTypeIndex: 4, ElementNullable: true),
            new("string", K.GeneratedString, false),                                    // 6
            new("product", K.GeneratedStruct, false, Fields: [new(0, "Stock", 1, 1, true),
                new(1, "Labels", 5, 2, IsLengthDelimited: true)]),
            new("product?", K.GeneratedNullable, false, 7),
            new("catalog", K.GeneratedMap, false, 8, KeyTypeIndex: 6, ElementNullable: true),
            new("System.Collections.Immutable.ImmutableArray<int>", K.Array, false, 0), // 10
            new("optionalArray", K.GeneratedNullable, false, 10),
            new("DateTime", K.DotNetDateTime, false),
            new("Guid", K.DotNetGuid, false),
            new("Guid?", K.Nullable, false, 13),
            new("Uuid", K.Uuid),
            new("builtIn", K.BuiltInNullable, false, 0),
            new("optionalCollection", K.GeneratedNullable, false, 9),
            new("optionalInt", K.GeneratedNullable, false, 0)
        ];
        var schema = original with
        {
            Types = types,
            Enums = null,
            Methods = Enumerable.Range(0, types.Length)
                .Select(i => new SchemaMethodDescriptor($"Get{i}", 100 + i, (ulong)(100 + i), -1, i)).ToArray()
        };
        var view = SharpLinkDynamicClient.Create(client, document with { Utf8Json = SharpLinkSchemaCodec.Encode(schema) });
        using var emit = new SharpLinkEmitClient(view);
        Verify(1, null, "null", new byte[8]);
        Verify(1, 7, "7", [1, 0, 0, 0, 7, 0, 0, 0]);
        Verify(1, 0, "0", [1, 0, 0, 0, 0, 0, 0, 0]);
        Verify(3, null, "null", [255]);
        Verify(3, false, "false", [0]);
        Verify(3, true, "true", [1]);
        Verify(16, 7, "7", [1, 7, 0, 0, 0]);
        Verify(16, null, "null", new byte[5]);
        Verify(18, 7, "7", [1, 7, 0, 0, 0]);
        Verify(18, null, "null", [0]);
        Reject(18, new byte[5]);
        Reject(1, [1, 1, 0, 0, 7, 0, 0, 0]);
        Reject(3, [2]);
        Reject(16, [0, 0, 1, 0, 0]);
        Reject(8, [1]);
        Reject(8, [2]);
        Verify(5, null, "null", [255, 255, 255, 255]);
        Verify(5, new Dictionary<string, int?>(), "{}", new byte[4]);
        var labels = new Dictionary<string, int?> { [""] = null, ["tea"] = 7 };
        Verify(5, labels, """{"":null,"tea":7}""");
        Reject(5, [254, 255, 255, 255]);
        Reject(5, [1, 0, 0, 0, 255, 255, 255, 255, 0, 0, 0, 0, 0, 0, 0, 0]);
        var duplicate = new byte[28];
        duplicate[0] = 2;
        Reject(5, duplicate);
        Verify(9, null, "null", [0]);
        Verify(9, Activator.CreateInstance(emit.GetValueType(9)), "{}", [1]);
        var catalog = (IDictionary)Activator.CreateInstance(emit.GetValueType(9))!;
        catalog["one"] = emit.Create(7, 7, labels);
        catalog["two"] = emit.Create(7, null, labels);
        catalog["three"] = null;
        const string products = """
            {"one":[7,{"":null,"tea":7}],"two":[null,{"":null,"tea":7}],"three":null}
            """;
        var encoded = Verify(9, catalog, products);
        Verify(17, catalog, products);
        encoded[1]++;
        Reject(9, encoded);
        VerifyOptionalCollection(17, null, "null", [0]);
        VerifyOptionalCollection(17, Activator.CreateInstance(emit.GetValueType(9)), "{}", [1, 1]);
        // A present map cannot also carry the null count. A default immutable array has its own JSON value.
        byte[] nullMap = [1, 0];
        Reject(17, nullMap);
        using (var sink = new Utf8JsonWriter(Stream.Null))
            Ensure(CaptureException(() => StreamingJsonSharpPackTranscoder.TranscodeBinaryToJson(nullMap, schema, 17, sink))
                is SharpLinkException { Code: SharpLinkErrorCode.ProtocolViolation }, "Interpreter accepted null in a present map.");
        VerifyOptionalCollection(11, null, "null", [0]);
        VerifyOptionalCollection(11, new EmitImmutableArray(null), """{"$default":true}""", [1, 255, 255, 255, 255]);
        VerifyOptionalCollection(11, new EmitImmutableArray(Array.Empty<int>()), "[]", [1, 0, 0, 0, 0]);
        VerifyOptionalCollection(11, new EmitImmutableArray(new[] { 7 }), "[7]", [1, 1, 0, 0, 0, 7, 0, 0, 0]);
        var id = new Guid("00112233-4455-6677-8899-aabbccddeeff");
        const string guidJson = "\"00112233-4455-6677-8899-aabbccddeeff\"";
        Verify(13, id, guidJson, Convert.FromHexString("33221100554477668899AABBCCDDEEFF"));
        Verify(15, new PortableUuid(id), guidJson, Convert.FromHexString("00112233445566778899AABBCCDDEEFF"));
        Verify(14, id, guidJson, [1, 0, 0, 0, .. id.ToByteArray()]);
        Verify(14, null, "null", new byte[20]);
        foreach (var kind in new[] { DateTimeKind.Local, DateTimeKind.Unspecified, DateTimeKind.Utc })
        {
            var value = DateTime.SpecifyKind(DateTime.UnixEpoch, kind);
            var data = Encode(12, value);
            Ensure(emit.GetCodec(12).Deserialize(new ReadOnlySequence<byte>(data)) is DateTime result &&
                result.Kind == kind && result.Ticks == value.Ticks, "DateTime preserves Kind and ticks");
        }

        byte[] Encode(int index, object? value)
        {
            var output = new ArrayBufferWriter<byte>();
            emit.GetCodec(index).Serialize(value, output);
            return output.WrittenSpan.ToArray();
        }

        void VerifyOptionalCollection(int index, object? value, string json, byte[] vector)
        {
            Verify(index, value, json, vector);
            var output = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(output))
                StreamingJsonSharpPackTranscoder.TranscodeBinaryToJson(vector, schema, index, writer);
            Ensure(Encoding.UTF8.GetString(output.WrittenSpan) == json, $"Interpreter changed optional collection {json}.");
        }

        byte[] Verify(int index, object? value, string json, byte[]? vector = null)
        {
            var expected = new ArrayBufferWriter<byte>();
            StreamingJsonSharpPackTranscoder.TranscodeJsonToBinary(Encoding.UTF8.GetBytes(json), schema, index, expected);
            var bytes = Encode(index, value);
            Ensure(bytes.AsSpan().SequenceEqual(expected.WrittenSpan) &&
                (vector is null || bytes.AsSpan().SequenceEqual(vector)), $"byte parity at {index}");
            var copy = emit.GetCodec(index).Deserialize(new ReadOnlySequence<byte>(bytes));
            Ensure(Encode(index, copy).AsSpan().SequenceEqual(bytes), $"round trip at {index}");
            Reject(index, bytes[..^1]);
            Reject(index, [.. bytes, 0]);
            return bytes;
        }

        void Reject(int index, byte[] data) => Ensure(CaptureException(() =>
            emit.GetCodec(index).Deserialize(new ReadOnlySequence<byte>(data))) is SharpLinkException
        { Code: SharpLinkErrorCode.DataLoss }, $"reject malformed payload at {index}");
    }

    [Test]
    public async Task EmitGeneratedStringPreservesClrCodeUnitsWithoutRelaxingPortableText()
    {
        await using var client = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", 1)
            .UseRequestTimeout().BuildSchemaOnlyClient();
        var document = CachedSchema(SchemaManifest());
        var schema = SharpLinkSchemaCodec.Decode(document.Utf8Json.Span) with
        {
            Types = [new("string", K.GeneratedString, false), new("string", K.String)],
            Enums = null,
            Methods = [new("Generated", 100, 100, -1, 0), new("Portable", 101, 101, -1, 1)]
        };
        var view = SharpLinkDynamicClient.Create(client, document with { Utf8Json = SharpLinkSchemaCodec.Encode(schema) });
        using var emit = new SharpLinkEmitClient(view);
        using var context = new SharpLinkRuntimeContextBuilder().Build();
        var canonical = context.Codecs.GetCodec<string?>();
        var text = new string(['\uD800', 'X', '\uDC00']);
        Verify(text, [6, 0, 0, 0, 0, 0xD8, 0x58, 0, 0, 0xDC]);
        Verify(null, [255, 255, 255, 255]);
        Verify("", [0, 0, 0, 0]);
        Reject(0, [1, 0, 0, 0, 0x58]); // Odd byte count.
        Reject(0, [254, 255, 255, 255]);
        Reject(1, [1, 0, 0, 0, 0, 0xD8]); // Invalid portable UTF-16.
        Reject(1, [252, 255, 255, 255, 1, 0, 0, 0, 0xED, 0xA0, 0x80]); // Invalid UTF-8.
        Ensure(CaptureException(() => emit.GetCodec(1).Serialize(text, new ArrayBufferWriter<byte>())) is
            SharpLinkException { Code: SharpLinkErrorCode.InvalidArgument }, "Portable text accepted an isolated surrogate.");

        VerifyTaggedStrings(client, context.Codecs.GetCodec<ProjectedRow<string?>>());

        void Verify(string? value, byte[] expected)
        {
            var bytes = CodecVectorChecks.RoundTrip("CLR string", canonical, value, expected);
            var echoed = CodecVectorChecks.RoundTrip("Emit string", emit.GetCodec(0), value, bytes);
            Ensure(canonical.Deserialize(new ReadOnlySequence<byte>(echoed)) == value, "Changed UTF-16 code units.");
        }

        void Reject(int index, byte[] bytes) => Ensure(CaptureException(() =>
            emit.GetCodec(index).Deserialize(new ReadOnlySequence<byte>(bytes))) is SharpLinkException
        { Code: SharpLinkErrorCode.DataLoss }, "Accepted an invalid string payload.");
    }

    private static void VerifyTaggedStrings(ISharpLinkClient client, IRpcCodec<ProjectedRow<string?>> generated)
    {
        var document = SharpLinkGeneratedSchemas.Get<IDtoProjection>().ToArray();
        var schema = SharpLinkSchemaCodec.Decode(document);
        var entry = new SharpLinkSchemaEntry(schema.ContractId, typeof(IDtoProjection).FullName!, schema.AssemblyHash);
        using var emit = new SharpLinkEmitClient(SharpLinkDynamicClient.Create(client, new(entry, document)));
        var root = schema.Methods.Single(m => m.Name == nameof(IDtoProjection.EchoAsync)).ResponseTypeIndex;
        var emitted = emit.GetCodec(root);

        // Value is null and Label is empty. The required, nullable Note carries its presence in the key.
        Verify(null, [1, 8, 22, 0, 0, 0, 0, 24, 0]);
        Verify("", [1, 8, 22, 0, 0, 0, 0, 30, 0, 0, 0, 0, 0]);
        Verify("茶", [1, 8, 22, 0, 0, 0, 0, 30, 2, 0, 0, 0, 0x36, 0x83, 0]);

        // A non-null key cannot be followed by the standalone string's null marker.
        byte[] invalid = [1, 8, 22, 0, 0, 0, 0, 30, 255, 255, 255, 255, 0];
        using var sink = new Utf8JsonWriter(Stream.Null);
        var error = CaptureException(() =>
            StreamingJsonSharpPackTranscoder.TranscodeBinaryToJson(invalid, schema, root, sink));
        for (var split = 0; split < invalid.Length; split++)
        {
            var input = split == 0 ? new ReadOnlySequence<byte>(invalid) :
                GeneratedCollectionBudgetTests.Split(invalid, split);
            var staticError = CaptureException(() => generated.Deserialize(input));
            var emitError = CaptureException(() => emitted.Deserialize(input));
            Ensure(staticError is SharpLinkException { Code: SharpLinkErrorCode.DataLoss } &&
                emitError is SharpLinkException { Code: SharpLinkErrorCode.DataLoss } &&
                error is SharpLinkException { Code: SharpLinkErrorCode.ProtocolViolation },
                $"Tagged string length -1 at split {split}. Static {Outcome(staticError)}, " +
                $"Emit {Outcome(emitError)}, interpreter {Outcome(error)}.");
        }

        static string Outcome(Exception? e) => e is SharpLinkException rpc ? rpc.Code.ToString() :
            e?.GetType().Name ?? "accepted";

        void Verify(string? note, byte[] expected)
        {
            CodecVectorChecks.RoundTrip("Static row", generated, new ProjectedRow<string?> { Note = note }, expected);
            CodecVectorChecks.RoundTrip("Emit row", emitted, emit.Create(root, null, "", note), expected);
            var json = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(json))
                StreamingJsonSharpPackTranscoder.TranscodeBinaryToJson(expected, schema, root, writer);
            using var result = JsonDocument.Parse(json.WrittenMemory);
            Ensure(result.RootElement.GetProperty("Note").GetString() == note, "Interpreter changed the tagged string.");
            var bytes = new ArrayBufferWriter<byte>();
            StreamingJsonSharpPackTranscoder.TranscodeJsonToBinary(json.WrittenSpan, schema, root, bytes);
            Ensure(bytes.WrittenSpan.SequenceEqual(expected), "Interpreter changed the tagged wire format.");
        }
    }
}
