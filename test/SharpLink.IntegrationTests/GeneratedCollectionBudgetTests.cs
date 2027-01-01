namespace SharpLink.IntegrationTests;

public sealed class GeneratedCollectionBudgetTests
{
    private const int Limit = RpcGeneratedCodecWire.MaximumCollectionItems;

    [Test]
    public void JaggedArraysShareOneWriteBudget()
    {
        using var context = new SharpLinkRuntimeContextBuilder().Build();
        var codec = context.Codecs.GetCodec<int[][]>();
        using var writer = new PooledByteBufferWriter();
        int[][] rows = [new int[Limit / 2], new int[Limit / 2]];
        ExpectExhausted(() => codec.Serialize(rows, writer));

        // The two outer slots leave room for exactly Limit - 2 integers.
        rows = [new int[Limit / 2 - 1], new int[Limit / 2 - 1]];
        writer.Clear();
        codec.Serialize(rows, writer);
        if (!writer.WrittenSpan.SequenceEqual(Rows(Limit / 2 - 1)))
            throw new Exception("The expansion limit changed the generated wire format.");
    }

    [Test]
    public void GeneratedCollectionCountsRequireTheShortestRepresentationAcrossSegments()
    {
        using var context = new SharpLinkRuntimeContextBuilder().Build();
        var codec = context.Codecs.GetCodec<int[][]>();
        byte[][] valid = [[0], [1], Rows(1)];
        foreach (var bytes in valid)
        {
            var decoded = codec.Deserialize(new ReadOnlySequence<byte>(bytes));
            using var writer = new PooledByteBufferWriter();
            codec.Serialize(decoded!, writer);
            if (!writer.WrittenSpan.SequenceEqual(bytes))
                throw new InvalidDataException("A canonical generated count changed on round-trip.");

            byte[] overlong = [(byte)(bytes[0] | 0x80), 0, .. bytes[1..]];
            for (var split = 0; split <= 2; split++)
            {
                try { codec.Deserialize(split == 0 ? new ReadOnlySequence<byte>(overlong) : Split(overlong, split)); }
                catch (SharpLinkException e) when (e.Code == SharpLinkErrorCode.DataLoss) { continue; }
                throw new InvalidDataException("A redundant terminal count byte was accepted.");
            }
        }

        // 128 is a genuine two-byte marker for 127 elements.
        using var many = new PooledByteBufferWriter();
        codec.Serialize(Enumerable.Repeat(Array.Empty<int>(), 127).ToArray(), many);
        if (!many.WrittenSpan.StartsWith((ReadOnlySpan<byte>)[128, 1]) ||
            codec.Deserialize(Split(many.WrittenMemory, 1)) is not { Length: 127 })
            throw new InvalidDataException("A minimal multi-byte count did not round-trip.");
    }

    [Test]
    public void JaggedArraysShareOneReadBudget()
    {
        using var context = new SharpLinkRuntimeContextBuilder().Build();
        var codec = context.Codecs.GetCodec<int[][]>();
        var bytes = Rows(Limit / 2);
        ExpectExhausted(() => codec.Deserialize(new ReadOnlySequence<byte>(bytes)));
        // Split within the second built-in count to exercise the slow path.
        var split = 1 + 2 * sizeof(int) + (Limit / 2 * sizeof(int)) + sizeof(int) + 1;
        ExpectExhausted(() => codec.Deserialize(Split(bytes, split)));

        var exact = Split(Rows(Limit / 2 - 1), 6);
        ReadRoot();
        Parallel.Invoke(ReadRoot, ReadRoot);

        void ReadRoot()
        {
            var rows = codec.Deserialize(exact);
            if (rows is not { Length: 2 } || rows[0].Length != Limit / 2 - 1 || rows[1].Length != Limit / 2 - 1)
                throw new Exception("A root operation must have its own expansion budget.");
        }
    }

    [Test]
    public void DtoSiblingsShareTheBudgetAndByteStringsRemainScalars()
    {
        using var context = new SharpLinkRuntimeContextBuilder().Build();
        var codec = context.Codecs.GetCodec<GeneratedCollectionBudgetEnvelope>();
        using var writer = new PooledByteBufferWriter();
        var value = new GeneratedCollectionBudgetEnvelope
        {
            Rows = [new int[Limit - 3]],
            Tail = [1],
            Payloads = [new byte[Limit + 1]]
        };
        codec.Serialize(value, writer);
        var result = codec.Deserialize(Split(writer.WrittenMemory, 2));
        if (result?.Payloads[0].Length != Limit + 1)
            throw new Exception("Byte strings must be bounded by bytes only.");

        // The original rows fit by themselves. The second sibling now exhausts
        // the remaining budget before the byte-string collection is visited.
        value.Tail = [1, 2, 3];
        writer.Clear();
        ExpectExhausted(() => codec.Serialize(value, writer));

        // Build an independently framed invalid value without calling the root encoder.
        writer.Clear();
        RpcGeneratedCodecWire.WritePresence(writer, true);
        WriteField(1, value.Rows);
        WriteField(2, value.Tail);
        RpcGeneratedCodecWire.WriteObjectEnd(writer);
        ExpectExhausted(() => codec.Deserialize(Split(writer.WrittenMemory, writer.WrittenCount - 14)));

        void WriteField<T>(uint id, T data)
        {
            RpcGeneratedCodecWire.WriteFieldKey(writer, id, RpcGeneratedWireType.LengthDelimited);
            var token = RpcGeneratedCodecWire.BeginLength(writer);
            context.Codecs.GetCodec<T>().Serialize(data, writer);
            RpcGeneratedCodecWire.EndLength(writer, token);
        }
    }

    [Test]
    public void MapsChargeEntriesAndNestedValuesBeforeAllocation()
    {
        using var context = new SharpLinkRuntimeContextBuilder().Build();
        var codec = context.Codecs.GetCodec<Dictionary<string, int[][]>>();
        using var writer = new PooledByteBufferWriter();
        var value = new Dictionary<string, int[][]> { ["row"] = [new int[Limit - 2]] };
        codec.Serialize(value, writer);
        if (codec.Deserialize(new ReadOnlySequence<byte>(writer.WrittenMemory))?["row"][0].Length != Limit - 2)
            throw new Exception("A map must charge once for each key and value pair.");
        writer.Clear();
        value["row"] = [new int[Limit - 1]];
        ExpectExhausted(() => codec.Serialize(value, writer));
    }

    internal static byte[] Rows(int count)
    {
        using var writer = new PooledByteBufferWriter();
        RpcGeneratedCodecWire.WriteCollectionCount(writer, 2, false);
        for (var i = 0; i < 2; i++)
        {
            RpcGeneratedCodecWire.WriteUnmanaged(writer, sizeof(int) * (count + 1));
            RpcGeneratedCodecWire.WriteUnmanaged(writer, count);
            writer.GetSpan(count * sizeof(int))[..(count * sizeof(int))].Clear();
            writer.Advance(count * sizeof(int));
        }
        return writer.WrittenSpan.ToArray();
    }

    internal static ReadOnlySequence<byte> Split(ReadOnlyMemory<byte> bytes, int offset)
    {
        var first = new Segment(bytes[..offset]);
        var last = first.Append(bytes[offset..]);
        return new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);
    }

    private sealed class Segment : ReadOnlySequenceSegment<byte>
    {
        public Segment(ReadOnlyMemory<byte> bytes) => Memory = bytes;

        public Segment Append(ReadOnlyMemory<byte> bytes)
        {
            var last = new Segment(bytes) { RunningIndex = Memory.Length };
            Next = last;
            return last;
        }
    }

    internal static void ExpectExhausted(Action action)
    {
        try { action(); }
        catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.ResourceExhausted) { return; }
        throw new Exception("Accepted a value exceeding the aggregate item budget.");
    }
}

[RpcSerializable]
public sealed class GeneratedCollectionBudgetEnvelope
{
    [RpcMember(1)] public int[][] Rows { get; set; } = [];
    [RpcMember(2)] public int[] Tail { get; set; } = [];
    [RpcMember(3)] public byte[][] Payloads { get; set; } = [];
    [RpcMember(4)] public Dictionary<string, int[][]> Map { get; set; } = new();
}
