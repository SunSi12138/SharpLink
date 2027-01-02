using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text.Json;
using SharpLink.Schema;
using K = SharpLink.Schema.SchemaTypeKind;

namespace SharpLink.UnitTests.Protocol;

public sealed class WireShapeV5Tests
{
    private static readonly SharpLinkContractSchema Schema = new("Stock", "1", 17,
        [
            new("int", K.Int32),
            new("int?", K.Nullable, ElementTypeIndex: 0),
            new("int?", K.BuiltInNullable, false, 0),
            new("int?", K.GeneratedNullable, false, 0),
            new("Guid", K.DotNetGuid, false),
            new("Product", K.Struct, false, Fields: [new(0, "Code", 4)]),
            new("Products", K.Array, false, 5),
            new("bool", K.Bool),
            new("flags", K.Array, ElementTypeIndex: 7),
            new("batches", K.GeneratedArray, false, 8),
            new("int[]", K.Array, ElementTypeIndex: 0),
            new("State", K.Enum, ElementTypeIndex: 0)
        ],
        [
            new("Get", 1, 1, -1, 0),
            new("Put", 2, 2, -1, 0, Kind: SchemaMethodKind.NamedStream,
                Streams: [new(0, "first", 8), new(1, "second", 6)])
        ]);

    [Test]
    public void ScalarVectorsRoundTripAcrossAllSplitPoints()
    {
        Console.WriteLine($"TFM={AppContext.TargetFrameworkName} OS={RuntimeInformation.OSDescription} " +
            $"arch={RuntimeInformation.ProcessArchitecture} schema={SharpLinkGeneratedManifestVersions.Schema}");
        Equal(SharpPackRpcCodec.Create<int?>(new()), 1, 7, "7"u8, [1, 0, 0, 0, 7, 0, 0, 0]);
        Equal(SharpPackRpcCodec.Create<int?>(new()), 1, null, "null"u8, new byte[8]);
        Equal(NullableInt32Codec.Instance, 2, 7, "7"u8, [1, 7, 0, 0, 0]);
        Equal(NullableInt32Codec.Instance, 2, null, "null"u8, new byte[5]);
        Equal(Int32Codec.Instance, 11, int.MinValue, "-2147483648"u8, [0, 0, 0, 128]);
        Equal(GuidCodec.Instance, 4, new Guid("00112233-4455-6677-8899-aabbccddeeff"),
            "\"00112233-4455-6677-8899-aabbccddeeff\""u8, Convert.FromHexString("33221100554477668899AABBCCDDEEFF"));
        Ensure(WireShape.Get(Schema, 1).LayoutId != WireShape.Get(Schema, 2).LayoutId &&
            WireShape.Get(Schema, 2).LayoutId != WireShape.Get(Schema, 3).LayoutId, "Ambiguous nullable layout.");
        Ensure(Encode(3, "null"u8).AsSpan().SequenceEqual(new byte[] { 0 }), "Generated null must omit the payload.");
        Ensure(Encode(10, "[]"u8).AsSpan().SequenceEqual(new byte[4]), "Zero count is a present collection.");
    }

    [Test]
    public void InvalidPaddingImpossibleCountsAndExpansionAcrossFramesAreRejected()
    {
        Reject(1, [1, 1, 0, 0, 7, 0, 0, 0]);
        Reject(1, [0, 0, 0, 0, 7, 0, 0, 0]);
        Reject(2, [0, 7, 0, 0, 0]);
        Reject(10, [1, 0, 0, 0, 7]);
        Reject(10, [255, 255, 255, 127]);

        // Individually legal counts. The parent and the inner count exceed the
        // aggregate budget before any of the million Boolean values are expanded.
        var count = RpcGeneratedCodecWire.MaximumCollectionItems;
        var bytes = new byte[9 + count];
        bytes[0] = 2;
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(1), count + 4);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(5), count);
        Reject(9, bytes, SharpLinkErrorCode.ResourceExhausted);
        Ensure(Encode(8, "[true]"u8).Length == 5, "Budget leaked into the next conversion.");
    }

    [Test]
    public void PortabilityReportsTheActualNonPortableStreamField()
    {
        SharpLinkPortableWireProfile.ValidateMethod(Schema, 1);
        try { SharpLinkPortableWireProfile.ValidateMethod(Schema, 2); }
        catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.Unimplemented &&
            error.Message.Contains("Put.streams[second].element.Code", StringComparison.Ordinal))
        {
            return;
        }
        throw new Exception("A nonportable stream element was admitted.");
    }

    private static void Equal<T>(IRpcCodec<T> codec, int index, T value, ReadOnlySpan<byte> json, byte[] vector)
    {
        var writer = new ArrayBufferWriter<byte>();
        codec.Serialize(value, writer);
        Ensure(writer.WrittenSpan.SequenceEqual(vector), "Static codec vector mismatch.");
        Ensure(Encode(index, json).AsSpan().SequenceEqual(vector), "Schema vector mismatch.");
        for (var split = 0; split <= vector.Length; split++)
        {
            var first = new Segment(vector.AsMemory(0, split));
            var last = first.Append(vector.AsMemory(split));
            var decoded = codec.Deserialize(new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length));
            Ensure(Equals(decoded, value), $"Split at {split}.");
        }
        for (var i = 0; i < vector.Length; i++) Reject(index, vector[..i]);
        Reject(index, [.. vector, 0]);
    }

    private static byte[] Encode(int index, ReadOnlySpan<byte> json)
    {
        var buffer = new ArrayBufferWriter<byte>();
        StreamingJsonSharpPackTranscoder.TranscodeJsonToBinary(json, Schema, index, buffer);
        return buffer.WrittenSpan.ToArray();
    }

    private static void Reject(int index, byte[] data, SharpLinkErrorCode code = SharpLinkErrorCode.ProtocolViolation)
    {
        using var writer = new Utf8JsonWriter(Stream.Null);
        try { StreamingJsonSharpPackTranscoder.TranscodeBinaryToJson(data, Schema, index, writer); }
        catch (SharpLinkException error) when (error.Code == code) { return; }
        throw new Exception("Invalid wire value passed schema validation.");
    }

    private sealed class Segment : ReadOnlySequenceSegment<byte>
    {
        public Segment(ReadOnlyMemory<byte> bytes) => Memory = bytes;

        public Segment Append(ReadOnlyMemory<byte> remaining)
        {
            var last = new Segment(remaining) { RunningIndex = Memory.Length };
            Next = last;
            return last;
        }
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
}
