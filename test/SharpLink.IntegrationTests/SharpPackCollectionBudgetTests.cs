using System.Text.Json;
using SharpLink.DynamicClient;
using SharpLink.DynamicClient.Emit;
using SharpLink.Schema;
using static SharpLink.IntegrationTests.GeneratedCollectionBudgetTests;

namespace SharpLink.IntegrationTests;

[RpcContract, SharpLinkDiscoverable]
public interface ISharpPackBudgetProbe : IService
{
    [NonCancellable]
    ValueTask<SharpPackBudgetEnvelope> PackAsync(PortableParcel parcel, int[] tail);

    [NonCancellable]
    ValueTask<SharpPackGroups> GroupsAsync();

    [NonCancellable]
    ValueTask<SharpPackPrivateCollection> FlagsAsync();
}

[SharpPackable]
public sealed partial class SharpPackGroups
{
    public Dictionary<string, List<int[]>> Rows { get; set; } = [];
}

[SharpPackable]
public sealed partial class SharpPackPrivateCollection
{
    private enum Flag : short { First = 1, Second = 2 }

    [SharpPackInclude]
    private Flag[] Flags { get; set; } = [];

    internal static SharpPackPrivateCollection Create() => new() { Flags = [Flag.First, Flag.Second] };
}

public sealed class SharpPackBudgetEnvelope
{
    [RpcMember(1)] public PortableParcel Parcel { get; set; } = new();
    [RpcMember(2)] public int[] Tail { get; set; } = [];
}

public sealed class SharpPackCollectionBudgetTests
{
    private const int Limit = RpcGeneratedCodecWire.MaximumCollectionItems;

    [Test]
    public async Task StaticEmitAndInterpreterShareSharpPackAndBuiltInCollectionBudget()
    {
        await using var client = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", 1)
            .UseRequestTimeout().BuildSchemaOnlyClient();
        var document = SharpLinkGeneratedSchemas.Get<ISharpPackBudgetProbe>().ToArray();
        var schema = SharpLinkSchemaCodec.Decode(document);
        var entry = new SharpLinkSchemaEntry(schema.ContractId, typeof(ISharpPackBudgetProbe).FullName!, schema.AssemblyHash);
        using var emit = new SharpLinkEmitClient(SharpLinkDynamicClient.Create(client, new(entry, document)));
        var root = schema.Methods.Single(m => m.Name == nameof(ISharpPackBudgetProbe.PackAsync)).ResponseTypeIndex;
        var parcelIndex = schema.Types[root].Fields![0].TypeIndex;
        var emitted = emit.GetCodec(root);
        using var context = new SharpLinkRuntimeContextBuilder().Build();
        var generated = context.Codecs.GetCodec<SharpPackBudgetEnvelope>();
        using var writer = new PooledByteBufferWriter();
        var parcel = new PortableParcel
        {
            Name = "茶",
            Data = [1, 2, 3],
            Numbers = new int[Limit - 2],
            Tags = new() { ["a"] = "b" },
            Rank = PortableRank.Priority,
            Limit = 7
        };
        var value = new SharpPackBudgetEnvelope { Parcel = parcel, Tail = [42, 43] };
        var tuple = emit.Create(parcelIndex, parcel.Name, parcel.Data, parcel.Numbers, parcel.Tags,
            (short)parcel.Rank, parcel.Limit);

        // Each sibling fits individually. Build a complete over-budget frame without
        // going through the root encoder so the read paths are tested independently.
        RpcGeneratedCodecWire.WritePresence(writer, true);
        WriteField(1, parcel);
        WriteField(2, value.Tail);
        RpcGeneratedCodecWire.WriteObjectEnd(writer);
        var invalid = writer.WrittenSpan.ToArray();
        var sequence = new ReadOnlySequence<byte>(invalid);
        ExpectExhausted(() => generated.Deserialize(sequence));
        ExpectExhausted(() => emitted.Deserialize(sequence));
        using (var json = new Utf8JsonWriter(Stream.Null))
            ExpectExhausted(() => StreamingJsonSharpPackTranscoder.TranscodeBinaryToJson(invalid, schema, root, json));
        writer.Clear();
        ExpectExhausted(() => generated.Serialize(value, writer));
        writer.Clear();
        ExpectExhausted(() => emitted.Serialize(emit.Create(root, tuple, value.Tail), writer));
        writer.Clear();
        var oversized = JsonSerializer.SerializeToUtf8Bytes(value);
        ExpectExhausted(() => StreamingJsonSharpPackTranscoder.TranscodeJsonToBinary(oversized, schema, root, writer));

        // The map contributes one entry, byte strings contribute none and the last
        // item belongs to the built-in array outside SharpPack.
        value.Tail = [42];
        writer.Clear();
        generated.Serialize(value, writer);
        var exact = writer.WrittenSpan.ToArray();
        sequence = new ReadOnlySequence<byte>(exact);
        writer.Clear();
        emitted.Serialize(emitted.Deserialize(sequence), writer);
        if (!writer.WrittenSpan.SequenceEqual(exact))
            throw new InvalidDataException("Emit changed the exact-limit static payload.");

        var output = new ArrayBufferWriter<byte>();
        using (var json = new Utf8JsonWriter(output))
            StreamingJsonSharpPackTranscoder.TranscodeBinaryToJson(writer.WrittenSpan, schema, root, json);
        writer.Clear();
        StreamingJsonSharpPackTranscoder.TranscodeJsonToBinary(output.WrittenSpan, schema, root, writer);
        var decoded = generated.Deserialize(new ReadOnlySequence<byte>(writer.WrittenMemory));
        if (!writer.WrittenSpan.SequenceEqual(exact) || decoded?.Tail is not [42] ||
            decoded.Parcel.Numbers.Length != Limit - 2 || decoded.Parcel.Tags["a"] != "b")
            throw new InvalidDataException("The interpreter and static codec disagree at the exact limit.");

        void WriteField<T>(uint id, T data)
        {
            RpcGeneratedCodecWire.WriteFieldKey(writer, id, RpcGeneratedWireType.LengthDelimited);
            var length = RpcGeneratedCodecWire.BeginLength(writer);
            context.Codecs.GetCodec<T>().Serialize(data, writer);
            RpcGeneratedCodecWire.EndLength(writer, length);
        }
    }

    [Test]
    public async Task SharpPackReadersDistinguishInvalidCountsFromAggregateExhaustion()
    {
        await using var client = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", 1)
            .UseRequestTimeout().BuildSchemaOnlyClient();
        var document = SharpLinkGeneratedSchemas.Get<IPortableWireProbe>().ToArray();
        var schema = SharpLinkSchemaCodec.Decode(document);
        var entry = new SharpLinkSchemaEntry(schema.ContractId, typeof(IPortableWireProbe).FullName!, schema.AssemblyHash);
        using var emit = new SharpLinkEmitClient(SharpLinkDynamicClient.Create(client, new(entry, document)));
        var root = schema.Methods.Single(m => m.Name == nameof(IPortableWireProbe.UpdateAsync)).ResponseTypeIndex;
        var emitted = emit.GetCodec(root);
        using var context = new SharpLinkRuntimeContextBuilder().Build();
        var generated = context.Codecs.GetCodec<PortableParcel>();

        // Both complete frames contain Limit + 1 entries. Only the first has an
        // invalid individual header. Raw SharpPack bypasses the RPC write budget.
        Reject(new PortableParcel { Numbers = new int[Limit + 1], Rank = PortableRank.Normal },
            SharpLinkErrorCode.DataLoss, SharpLinkErrorCode.ProtocolViolation);
        Reject(new PortableParcel { Numbers = new int[Limit], Tags = new() { ["x"] = "y" }, Rank = PortableRank.Normal },
            SharpLinkErrorCode.ResourceExhausted, SharpLinkErrorCode.ResourceExhausted);

        void Reject(PortableParcel parcel, SharpLinkErrorCode binaryError, SharpLinkErrorCode interpreterError)
        {
            var bytes = SharpPackSerializer.Serialize(parcel, new SharpPackSerializerContext());
            // Split within the array count after the object header and empty Name and Data.
            var sequence = Split(bytes, 1 + 2 * sizeof(int) + 1);
            ExpectError(() => generated.Deserialize(sequence), binaryError);
            ExpectError(() => emitted.Deserialize(sequence), binaryError);
            using var json = new Utf8JsonWriter(Stream.Null);
            ExpectError(() => StreamingJsonSharpPackTranscoder.TranscodeBinaryToJson(bytes, schema, root, json),
                interpreterError);
        }

        static void ExpectError(Action read, SharpLinkErrorCode expected)
        {
            try { read(); }
            catch (SharpLinkException e) when (e.Code == expected) { return; }
            throw new InvalidDataException($"Accepted a collection payload that should report {expected}.");
        }
    }

    [Test]
    public void PrivateSharpPackEnumArraysKeepTheirSchemaAndChargeTheRoot()
    {
        var schema = SharpLinkSchemaCodec.Decode(SharpLinkGeneratedSchemas.Get<ISharpPackBudgetProbe>().ToArray());
        var root = schema.Methods.Single(m => m.Name == nameof(ISharpPackBudgetProbe.FlagsAsync)).ResponseTypeIndex;
        var array = schema.Types[schema.Types[root].Fields!.Single().TypeIndex];
        if (array.Kind != SchemaTypeKind.Array || schema.Types[array.ElementTypeIndex].Kind != SchemaTypeKind.Enum)
            throw new InvalidDataException("The included private member lost its array or enum schema.");

        using var context = new SharpLinkRuntimeContextBuilder().Build();
        var codec = context.Codecs.GetCodec<SharpPackPrivateCollection>();
        var value = SharpPackPrivateCollection.Create();
        var bytes = SharpPackSerializer.Serialize(value, new SharpPackSerializerContext());
        var input = Split(bytes, 2);
        using var writer = new PooledByteBufferWriter();
        var budget = new RpcGeneratedCollectionBudget();
        budget.Charge(Limit - 1);
        ExpectExhausted(() => codec.Serialize(value, writer, ref budget));
        ExpectExhausted(() => codec.Deserialize(input, ref budget));

        writer.Clear();
        budget = default;
        budget.Charge(Limit - 4);
        var decoded = codec.Deserialize(input, ref budget);
        codec.Serialize(decoded!, writer, ref budget);
        ExpectExhausted(() => budget.Charge(1));
        if (!writer.WrittenSpan.SequenceEqual(bytes))
            throw new InvalidDataException("The private array registration changed the SharpPack wire format.");
    }

    [Test]
    public void SharpPackNestedFormattersChargeEveryLevelOnce()
    {
        using var context = new SharpLinkRuntimeContextBuilder().Build();
        var codec = context.Codecs.GetCodec<SharpPackGroups>();
        var value = new SharpPackGroups { Rows = new() { ["a"] = [[1, 2], []] } };
        var bytes = SharpPackSerializer.Serialize(value, new SharpPackSerializerContext());
        var input = new ReadOnlySequence<byte>(bytes);
        using var writer = new PooledByteBufferWriter();
        // One map entry, two list items and two integers in the inner arrays.
        var budget = new RpcGeneratedCollectionBudget();
        budget.Charge(Limit - 5);
        codec.Serialize(value, writer, ref budget);
        ExpectExhausted(() => budget.Charge(1));
        if (!writer.WrittenSpan.SequenceEqual(bytes))
            throw new InvalidDataException("The nested formatter changed SharpPack wire bytes.");
        budget = default;
        budget.Charge(Limit - 5);
        if (codec.Deserialize(input, ref budget)?.Rows["a"][0] is not [1, 2])
            throw new InvalidDataException("The nested formatter lost array items.");
        ExpectExhausted(() => budget.Charge(1));
    }

    [Test]
    public void SharpPackChecksIncomingBudgetBeforeExpandingTheMap()
    {
        using var context = new SharpLinkRuntimeContextBuilder().Build();
        var codec = context.Codecs.GetCodec<PortableParcel>();
        using var writer = new PooledByteBufferWriter();
        var value = new PortableParcel { Numbers = [7], Tags = new() { ["x"] = "y" } };
        codec.Serialize(value, writer);
        var bytes = writer.WrittenSpan.ToArray();
        // Object header, empty Name and Data, and a one-item int array precede Tags.
        // Split the map header itself, so preflight and decoding see segmented input.
        var input = Split(bytes, 1 + 4 * sizeof(int) + 1);
        writer.Clear();
        var budget = new RpcGeneratedCollectionBudget();
        budget.Charge(Limit - 1);
        ExpectExhausted(() => codec.Serialize(value, writer, ref budget));
        budget = default;
        budget.Charge(Limit - 1);
        ExpectExhausted(() => codec.Deserialize(input, ref budget));
        writer.Clear();
        codec.Serialize(codec.Deserialize(input)!, writer);
        if (!writer.WrittenSpan.SequenceEqual(bytes))
            throw new InvalidDataException("A rejected nested operation affected a new SharpPack root.");
    }
}
