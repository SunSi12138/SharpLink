using System.Collections.Immutable;
using System.Runtime.InteropServices;

namespace SharpLink.IntegrationTests;

public sealed class GeneratedManagedImmutableArrayCodecTests
{
    [Test]
    public void GeneratedCodecDistinguishesDefaultFromCanonicalEmpty()
    {
        using var context = new SharpLinkRuntimeContextBuilder().Build();
        var codec = GetGeneratedCodec(context);

        var defaultBytes = Serialize(codec, default);
        var emptyBytes = Serialize(codec, ImmutableArray<ManagedImmutableArrayItem>.Empty);

        Ensure(!defaultBytes.AsSpan().SequenceEqual(emptyBytes), "default and empty must use different count markers");
        Ensure(codec.Deserialize(new ReadOnlySequence<byte>(defaultBytes)).IsDefault,
            "the default marker must decode to a default immutable array");
        Ensure(codec.Deserialize(new ReadOnlySequence<byte>(emptyBytes)) == ImmutableArray<ManagedImmutableArrayItem>.Empty,
            "the empty marker must decode to the canonical empty backing array");
    }

    [Test]
    public void GeneratedCodecDecodesSegmentedItemsIntoIndependentOwningArrays()
    {
        using var context = new SharpLinkRuntimeContextBuilder().Build();
        var codec = GetGeneratedCodec(context);
        var value = ImmutableArray.Create(new ManagedImmutableArrayItem { Text = "first" },
            new ManagedImmutableArrayItem { Text = "第二" });
        var bytes = Serialize(codec, value);
        var head = new Segment(bytes.AsMemory(0, 2));
        var tail = head.Append(bytes.AsMemory(2));
        var sequence = new ReadOnlySequence<byte>(head, 0, tail, tail.Memory.Length);

        var first = codec.Deserialize(sequence);
        var second = codec.Deserialize(sequence);
        Ensure(!ReferenceEquals(ImmutableCollectionsMarshal.AsArray(first), ImmutableCollectionsMarshal.AsArray(second)),
            "each nonempty result must own its own array");
        Ensure(Serialize(codec, first).AsSpan().SequenceEqual(bytes), "generated managed collection wire round-trip");

        Array.Clear(bytes);
        Ensure(first.Length == 2 && first[0].Text == "first" && first[1].Text == "第二",
            "the decoded items must outlive the source buffer");
        Ensure(second.Length == 2 && second[0].Text == "first" && second[1].Text == "第二",
            "a second decode must not modify the earlier result");
    }

    [Test]
    public void GeneratedCodecStillRequiresCompleteInput()
    {
        using var context = new SharpLinkRuntimeContextBuilder().Build();
        var codec = GetGeneratedCodec(context);
        var emptyBytes = Serialize(codec, ImmutableArray<ManagedImmutableArrayItem>.Empty);
        var itemBytes = Serialize(codec, ImmutableArray.Create(new ManagedImmutableArrayItem { Text = "first" }));

        ExpectDataLoss(codec, [.. emptyBytes, 0]);
        ExpectDataLoss(codec, [.. itemBytes, 0]);
        ExpectDataLoss(codec, itemBytes[..^1]);
    }

    private static IRpcCodec<ImmutableArray<ManagedImmutableArrayItem>> GetGeneratedCodec(SharpLinkRuntimeContext context)
    {
        var codec = context.Codecs.GetCodec<ImmutableArray<ManagedImmutableArrayItem>>();
        Ensure(codec.GetType().Assembly == typeof(ManagedImmutableArrayItem).Assembly,
            "these checks must exercise the generated managed collection codec");
        return codec;
    }

    private static byte[] Serialize(
        IRpcCodec<ImmutableArray<ManagedImmutableArrayItem>> codec,
        ImmutableArray<ManagedImmutableArrayItem> value)
    {
        using var writer = new PooledByteBufferWriter();
        codec.Serialize(value, writer);
        return writer.WrittenSpan.ToArray();
    }

    private static void ExpectDataLoss(IRpcCodec<ImmutableArray<ManagedImmutableArrayItem>> codec, byte[] bytes)
    {
        try
        {
            _ = codec.Deserialize(new ReadOnlySequence<byte>(bytes));
        }
        catch (SharpLinkException exception) when (exception.Code == SharpLinkErrorCode.DataLoss)
        {
            return;
        }

        throw new InvalidOperationException("The generated collection codec should report DataLoss for incomplete consumption.");
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private sealed class Segment : ReadOnlySequenceSegment<byte>
    {
        internal Segment(ReadOnlyMemory<byte> memory) => Memory = memory;

        internal Segment Append(ReadOnlyMemory<byte> memory)
        {
            var next = new Segment(memory) { RunningIndex = RunningIndex + Memory.Length };
            Next = next;
            return next;
        }
    }
}

[RpcSerializable]
public sealed class ManagedImmutableArrayEnvelope
{
    [RpcMember(1)] public ImmutableArray<ManagedImmutableArrayItem> Items { get; set; }
}

[RpcSerializable]
public sealed class ManagedImmutableArrayItem
{
    [RpcMember(1)] public string Text { get; set; } = string.Empty;
}
