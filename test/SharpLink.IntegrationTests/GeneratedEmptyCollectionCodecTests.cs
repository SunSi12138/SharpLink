using System.Runtime.InteropServices;

namespace SharpLink.IntegrationTests;

public sealed class GeneratedEmptyCollectionCodecTests
{
    [Test]
    public void GeneratedEmptyCollectionsPreserveNullAndDefaultMarkers()
    {
        using var context = new SharpLinkRuntimeContextBuilder().Build();
        var arrays = GeneratedCodec<GeneratedEmptyCollectionItem[]>(context);
        var memories = GeneratedCodec<Memory<GeneratedEmptyCollectionItem>>(context);
        var readOnlyMemories = GeneratedCodec<ReadOnlyMemory<GeneratedEmptyCollectionItem>>(context);
        var nullBytes = Serialize(arrays, null!);
        var emptyBytes = Serialize(arrays, []);

        Ensure(!nullBytes.AsSpan().SequenceEqual(emptyBytes), "null and empty arrays retain distinct wire markers");
        Ensure(arrays.Deserialize(new ReadOnlySequence<byte>(nullBytes)) is null, "null array marker");
        var emptyInput = new ReadOnlySequence<byte>(emptyBytes);
        var emptyArray = arrays.Deserialize(emptyInput);
        Ensure(emptyArray is { Length: 0 }, "empty array marker");
        Ensure(ReferenceEquals(emptyArray, arrays.Deserialize(emptyInput)),
            "independent empty array decodes reuse canonical backing identity");
        Ensure(memories.Deserialize(new ReadOnlySequence<byte>(nullBytes)).Equals(default(Memory<GeneratedEmptyCollectionItem>)),
            "the reserved null marker retains the existing default Memory result");
        Ensure(readOnlyMemories.Deserialize(new ReadOnlySequence<byte>(nullBytes)).Equals(default(ReadOnlyMemory<GeneratedEmptyCollectionItem>)),
            "the reserved null marker retains the existing default ReadOnlyMemory result");
        Ensure(Serialize(memories, default).AsSpan().SequenceEqual(emptyBytes), "default Memory serializes as empty");
        Ensure(Serialize(readOnlyMemories, default).AsSpan().SequenceEqual(emptyBytes), "default ReadOnlyMemory serializes as empty");
        var emptyMemory = memories.Deserialize(new ReadOnlySequence<byte>(emptyBytes));
        var emptyReadOnlyMemory = readOnlyMemories.Deserialize(new ReadOnlySequence<byte>(emptyBytes));
        Ensure(emptyMemory.IsEmpty && !emptyMemory.Equals(default(Memory<GeneratedEmptyCollectionItem>)),
            "the empty Memory marker retains its distinction from the null/default marker");
        Ensure(emptyReadOnlyMemory.IsEmpty && !emptyReadOnlyMemory.Equals(default(ReadOnlyMemory<GeneratedEmptyCollectionItem>)),
            "the empty ReadOnlyMemory marker retains its distinction from the null/default marker");
        Ensure(emptyMemory.Equals(memories.Deserialize(emptyInput)),
            "independent empty Memory decodes compare equal");
        Ensure(emptyReadOnlyMemory.Equals(readOnlyMemories.Deserialize(emptyInput)),
            "independent empty ReadOnlyMemory decodes compare equal");
        Ensure(MemoryMarshal.TryGetArray<GeneratedEmptyCollectionItem>(
                emptyMemory, out var memoryArray) && memoryArray.Array is not null,
            "empty Memory remains array-backed");
        Ensure(MemoryMarshal.TryGetArray(
                emptyReadOnlyMemory, out var readOnlyArray) && readOnlyArray.Array is not null,
            "empty ReadOnlyMemory remains array-backed");
    }

    [Test]
    public void GeneratedEmptyCollectionsStillRequireCompleteValidInput()
    {
        using var context = new SharpLinkRuntimeContextBuilder().Build();
        VerifyMalformedInput(GeneratedCodec<GeneratedEmptyCollectionItem[]>(context));
        VerifyMalformedInput(GeneratedCodec<Memory<GeneratedEmptyCollectionItem>>(context));
        VerifyMalformedInput(GeneratedCodec<ReadOnlyMemory<GeneratedEmptyCollectionItem>>(context));
    }

    [Test]
    public void GeneratedNonemptyCollectionsOwnIndependentDecodedStorage()
    {
        using var context = new SharpLinkRuntimeContextBuilder().Build();
        GeneratedEmptyCollectionItem[] items = [new() { Text = "first" }, new() { Text = "第二" }];

        VerifyIndependentStorage(GeneratedCodec<GeneratedEmptyCollectionItem[]>(context), items,
            static value => value);
        VerifyIndependentStorage(GeneratedCodec<Memory<GeneratedEmptyCollectionItem>>(context), items.AsMemory(),
            static value => value);
        VerifyIndependentStorage(GeneratedCodec<ReadOnlyMemory<GeneratedEmptyCollectionItem>>(context), items.AsMemory(),
            static value => value);
    }

    [Test]
    public void GeneratedJaggedGenericCollectionsCompileAndRoundTrip()
    {
        using var context = new SharpLinkRuntimeContextBuilder().Build();
        List<GeneratedEmptyCollectionItem[]>[][] items =
        [
            [new() { new GeneratedEmptyCollectionItem[] { new() { Text = "nested" } } }]
        ];
        var arrays = GeneratedCodec<List<GeneratedEmptyCollectionItem[]>[][]>(context);
        var memories = GeneratedCodec<Memory<List<GeneratedEmptyCollectionItem[]>[]>>(context);
        var readOnlyMemories = GeneratedCodec<ReadOnlyMemory<List<GeneratedEmptyCollectionItem[]>[]>>(context);

        var arrayResult = arrays.Deserialize(Segmented(Serialize(arrays, items)));
        var memoryResult = memories.Deserialize(Segmented(Serialize(memories, items)));
        var readOnlyResult = readOnlyMemories.Deserialize(Segmented(Serialize(readOnlyMemories, items)));

        Ensure(arrayResult?[0][0][0][0].Text == "nested", "jagged generic array element decoding");
        Ensure(memoryResult.Span[0][0][0][0].Text == "nested", "jagged generic Memory element decoding");
        Ensure(readOnlyResult.Span[0][0][0][0].Text == "nested", "jagged generic ReadOnlyMemory element decoding");
    }

    [Test]
    public void GeneratedEmptyCollectionDecodersAllocateNoArraysAfterWarmup()
    {
        using var context = new SharpLinkRuntimeContextBuilder().Build();
        var empty = Segmented([1]);

        Ensure(MeasureEmptyDecode(GeneratedCodec<GeneratedEmptyCollectionItem[]>(context), empty) is { Length: 0 },
            "empty array decode result");
        Ensure(MeasureEmptyDecode(GeneratedCodec<Memory<GeneratedEmptyCollectionItem>>(context), empty).IsEmpty,
            "empty Memory decode result");
        Ensure(MeasureEmptyDecode(GeneratedCodec<ReadOnlyMemory<GeneratedEmptyCollectionItem>>(context), empty).IsEmpty,
            "empty ReadOnlyMemory decode result");
        Ensure(MeasureEmptyDecode(GeneratedCodec<List<GeneratedEmptyCollectionItem[]>[][]>(context), empty) is { Length: 0 },
            "empty jagged generic array decode result");
        Ensure(MeasureEmptyDecode(GeneratedCodec<Memory<List<GeneratedEmptyCollectionItem[]>[]>>(context), empty).IsEmpty,
            "empty jagged generic Memory decode result");
        Ensure(MeasureEmptyDecode(GeneratedCodec<ReadOnlyMemory<List<GeneratedEmptyCollectionItem[]>[]>>(context), empty).IsEmpty,
            "empty jagged generic ReadOnlyMemory decode result");
    }

    private static IRpcCodec<T> GeneratedCodec<T>(SharpLinkRuntimeContext context)
    {
        var codec = context.Codecs.GetCodec<T>();
        Ensure(codec.GetType().Assembly == typeof(GeneratedEmptyCollectionEnvelope).Assembly,
            "the test must use the real generated managed collection codec");
        return codec;
    }

    private static byte[] Serialize<T>(IRpcCodec<T> codec, T value)
    {
        using var writer = new PooledByteBufferWriter();
        codec.Serialize(value, writer);
        return writer.WrittenSpan.ToArray();
    }

    private static void VerifyMalformedInput<T>(IRpcCodec<T> codec)
    {
        // Count markers are 0 for null/default and 1 for an empty collection.
        // Splitting after the marker forces the trailing-byte check across segments.
        ExpectDataLoss(codec, Segmented([0, 0]));
        ExpectDataLoss(codec, Segmented([1, 0]));
        ExpectDataLoss(codec, ReadOnlySequence<byte>.Empty);
        ExpectDataLoss(codec, Segmented([0x80]));
        ExpectDataLoss(codec, Segmented([2]));
    }

    private static void ExpectDataLoss<T>(IRpcCodec<T> codec, ReadOnlySequence<byte> bytes)
    {
        try
        {
            _ = codec.Deserialize(bytes);
        }
        catch (SharpLinkException exception) when (exception.Code == SharpLinkErrorCode.DataLoss)
        {
            return;
        }
        throw new InvalidOperationException("Incomplete, trailing or malformed collection bytes must report DataLoss.");
    }

    private static void VerifyIndependentStorage<T>(
        IRpcCodec<T> codec,
        T value,
        Func<T, ReadOnlyMemory<GeneratedEmptyCollectionItem>> getItems)
    {
        var bytes = Serialize(codec, value);
        var sequence = Segmented(bytes);
        var first = codec.Deserialize(sequence)!;
        var second = codec.Deserialize(sequence)!;
        var firstItems = getItems(first);
        var secondItems = getItems(second);

        Ensure(MemoryMarshal.TryGetArray(firstItems, out var firstArray) &&
               MemoryMarshal.TryGetArray(secondItems, out var secondArray) &&
               !ReferenceEquals(firstArray.Array, secondArray.Array), "nonempty decodes own distinct arrays");
        Ensure(firstItems.Length == 2 && secondItems.Length == 2 &&
               firstItems.Span[0].Text == "first" && secondItems.Span[1].Text == "第二", "segmented item decoding");
        Ensure(Serialize(codec, second).AsSpan().SequenceEqual(bytes), "nonempty collection wire round-trip");

        firstArray.Array![firstArray.Offset] = new GeneratedEmptyCollectionItem { Text = "changed" };
        Array.Clear(bytes);
        Ensure(secondItems.Span[0].Text == "first" && secondItems.Span[1].Text == "第二",
            "later results do not alias an earlier result or the source buffer");
    }

    private static T? MeasureEmptyDecode<T>(IRpcCodec<T> codec, ReadOnlySequence<byte> sequence)
    {
        const int iterations = 8192;
        // Warm the same generic call site and loop that will be measured.
        // Separate loops can first tier up in the allocation window.
        DecodeBatch(codec, sequence, iterations);
        DecodeBatch(codec, sequence, iterations);

        var before = GC.GetAllocatedBytesForCurrentThread();
        DecodeBatch(codec, sequence, iterations);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        var result = DecodeSink<T>.Value;
        DecodeSink<T>.Value = default;

        Ensure(allocated == 0, $"generated empty {typeof(T)} decode allocated {allocated} bytes in {iterations} iterations");
        Console.WriteLine($"GENERATED_EMPTY_COLLECTION type={typeof(T)} allocated={allocated} iterations={iterations}");
        return result;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void DecodeBatch<T>(IRpcCodec<T> codec, ReadOnlySequence<byte> sequence, int iterations)
    {
        for (var index = 0; index < iterations; index++)
            DecodeSink<T>.Value = codec.Deserialize(sequence);
    }

    private static ReadOnlySequence<byte> Segmented(byte[] bytes)
    {
        var split = bytes.Length > 1 ? 1 : 0;
        var first = new Segment(bytes.AsMemory(0, split));
        var last = first.Append(bytes.AsMemory(split));
        return new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private static class DecodeSink<T>
    {
        internal static T? Value;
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
public sealed class GeneratedEmptyCollectionEnvelope
{
    [RpcMember(1)] public GeneratedEmptyCollectionItem[] Array { get; set; } = [];
    [RpcMember(2)] public Memory<GeneratedEmptyCollectionItem> Memory { get; set; }
    [RpcMember(3)] public ReadOnlyMemory<GeneratedEmptyCollectionItem> ReadOnlyMemory { get; set; }
    [RpcMember(4)] public List<GeneratedEmptyCollectionItem[]>[][] NestedArray { get; set; } = [];
    [RpcMember(5)] public Memory<List<GeneratedEmptyCollectionItem[]>[]> NestedMemory { get; set; }
    [RpcMember(6)] public ReadOnlyMemory<List<GeneratedEmptyCollectionItem[]>[]> NestedReadOnlyMemory { get; set; }
}

[RpcSerializable]
public sealed class GeneratedEmptyCollectionItem
{
    [RpcMember(1)] public string Text { get; set; } = string.Empty;
}
