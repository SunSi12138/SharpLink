namespace SharpLink.IntegrationTests;

[RpcContract]
public interface IDirectSpanRoundTrip : IService
{
    ValueTask<DirectSpanDto> EchoAsync(DirectSpanDto value, CancellationToken cancellationToken);
}

public sealed class GeneratedDirectDtoSpanTests
{
    private const long NaNBits = 0x7FF8_0000_1234_5678;

    [Test]
    public async Task GeneratedProxyAndStubShouldPreserveTheSameScalarAndTextBits()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var builder = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .ReplaceService<IDirectSpanRoundTrip>(new EchoService());
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = builder.Build();
        await server.StartAsync(timeout.Token);
        await using var client = SharpLinkClientBuilder.Create()
            .UseTcp(IPAddress.Loopback.ToString(), port)
            .UseRequestTimeout()
            .Build();
        await client.ConnectAsync(timeout.Token);
        var proxy = await client.PrepareTestServiceAsync<IDirectSpanRoundTrip>();
        var value = new DirectSpanDto
        {
            Text = new string('汉', 32 * 1024) + "\uD800\0",
            Number = int.MaxValue,
            Ratio = BitConverter.Int64BitsToDouble(NaNBits),
            Code = (SpanCode)short.MinValue,
            Status = SpanCode.Accepted,
            Tag = string.Empty,
            Id = Guid.NewGuid()
        };
        var reply = await proxy.EchoAsync(value, timeout.Token).AsTask().WaitAsync(timeout.Token);
        if (reply.Id != value.Id || reply.Code != value.Code || reply.Status != value.Status ||
            reply.Number != value.Number || reply.Text != value.Text || reply.Tag != value.Tag ||
            BitConverter.DoubleToInt64Bits(reply.Ratio) != NaNBits || reply.Optional is not null)
            throw new InvalidOperationException("The generated request or response changed the DTO.");
    }

    private sealed class EchoService : IDirectSpanRoundTrip
    {
        public ValueTask<DirectSpanDto> EchoAsync(DirectSpanDto value, CancellationToken cancellationToken)
            => ValueTask.FromResult(value);
    }

    [Test]
    public void OrderedFieldsShouldDecodeAtEverySegmentBoundary()
    {
        using var context = new SharpLinkRuntimeContextBuilder().Build();
        var codec = context.Codecs.GetCodec<DirectSpanDto>();
        foreach (var optional in new bool?[] { true, false, null })
        {
            var value = new DirectSpanDto
            {
                Text = "\uD800\0",
                Flag = true,
                Number = int.MinValue,
                Ratio = BitConverter.Int64BitsToDouble(NaNBits),
                Optional = optional,
                Tag = optional is null ? null : string.Empty,
                Id = new Guid("89abcdef-0123-4567-89ab-0123456789ab"),
                Code = (SpanCode)short.MinValue,
                Status = optional is null ? null : SpanCode.Accepted
            };
            var scalar = new ArrayBufferWriter<byte>();
            codec.Serialize(value, scalar);
            var bytes = scalar.WrittenMemory;
            using var packet = new PooledByteBufferWriter();
            packet.Write(new byte[] { 42 });
            codec.Serialize(value, packet);
            if (packet.WrittenSpan[0] != 42 || !packet.WrittenSpan[1..].SequenceEqual(bytes.Span))
                throw new InvalidOperationException("Direct DTO bytes must match the scalar encoding after a prefix.");
            Verify(new ReadOnlySequence<byte>(bytes));
            for (var offset = 0; offset <= bytes.Length; offset++)
            {
                var head = new Segment(bytes[..offset]);
                var tail = head.Append(ReadOnlyMemory<byte>.Empty).Append(bytes[offset..]);
                Verify(new ReadOnlySequence<byte>(head, 0, tail, tail.Memory.Length));
            }

            void Verify(ReadOnlySequence<byte> input)
            {
                var result = codec.Deserialize(input);
                if (result is not { Flag: true, Number: int.MinValue } || result.Text != value.Text ||
                    BitConverter.DoubleToInt64Bits(result.Ratio) != NaNBits ||
                    result.Optional != optional || result.Tag != value.Tag || result.Id != value.Id ||
                    result.Code != value.Code || result.Status != value.Status)
                    throw new InvalidOperationException("Direct DTO fields changed across segment boundaries.");
            }
        }
    }

    [Test]
    public void OrderedPrefixShouldPreserveTaggedDecodingAndRejectMalformedFields()
    {
        using var context = new SharpLinkRuntimeContextBuilder().Build();
        var codec = context.Codecs.GetCodec<DirectSpanDto>();
        // Presence, required empty string, true. Resume at an unknown field,
        // accept an overlong key and use the last value of the duplicate Boolean.
        byte[] prefix = [1, 14, 0, 0, 0, 0, 17, 1];
        byte[] reordered = [.. prefix, 81, 99, 41, 1, 0x91, 0, 0, 27, 4, 0, 0, 0, 0];
        var result = codec.Deserialize(new ReadOnlySequence<byte>(reordered));
        if (result is not { Text: "", Flag: false, Optional: true, Number: 4 })
            throw new InvalidOperationException("The ordered prefix must preserve tagged field semantics.");

        Reject([1, 0]); // missing required string
        Reject([.. prefix, 8, 0]); // duplicate required field is now null
        Reject([1, 14, 1, 0, 0, 0, 42, 0]); // odd UTF-16 length
        Reject([1, 14, 0xFE, 0xFF, 0xFF, 0xFF, 0]); // negative length
        Reject([1, 14, 0, 0, 0, 4, 0]); // above the string limit
        Reject([1, 14, 4, 0, 0, 0, 0, 0]); // truncated string
        Reject([.. prefix[..^1], 2, 0]); // non-canonical Boolean
        Reject([.. prefix, 26, 0, 0, 0]); // wrong wire type for Int32
        Reject([.. prefix, 27, 42, 0]); // truncated Int32
        Reject([.. prefix, 27, 0, 0, 0, 0, 36, 0, 0, 0, 0, 0, 0, 0, 0, 41, 2, 0]); // nullable Boolean
        Reject(prefix); // missing terminator
        Reject([.. prefix, 0, 0]); // trailing bytes

        void Reject(byte[] bytes)
        {
            try
            {
                _ = codec.Deserialize(new ReadOnlySequence<byte>(bytes));
            }
            catch (SharpLinkException exception) when (exception.Code == SharpLinkErrorCode.DataLoss)
            {
                return;
            }

            throw new InvalidOperationException($"Expected DataLoss for {Convert.ToHexString(bytes)}.");
        }
    }

    [Test]
    public void CollectionsShouldResumeAfterSegmentedOrTaggedItemsAtEveryBoundary()
    {
        using var context = new SharpLinkRuntimeContextBuilder().Build();
        var list = context.Codecs.GetCodec<List<DirectSpanDto>>();
        var array = context.Codecs.GetCodec<DirectSpanDto[]>();
        var dto = context.Codecs.GetCodec<DirectSpanDto>();
        var value = new DirectSpanDto
        {
            Text = "汉\uD800\0",
            Flag = true,
            Number = int.MinValue,
            Ratio = BitConverter.Int64BitsToDouble(NaNBits),
            Optional = false,
            Tag = "",
            Id = Guid.NewGuid(),
            Code = (SpanCode)short.MinValue,
            Status = SpanCode.Accepted
        };
        var ordered = EncodeItem(dto, value);
        // An unknown field and a duplicate Boolean encoded with an overlong key.
        byte[] extended = [.. ordered[..^1], 81, 99, 0x91, 0, 0, 0];
        byte[] reordered = [1, 41, 1, 14, 0, 0, 0, 0, 0];
        var last = EncodeItem(dto, new DirectSpanDto { Text = "last" });
        ReadOnlyMemory<byte> bytes = Frame(ordered, [0], extended, reordered, last);
        Verify(new ReadOnlySequence<byte>(bytes));
        for (var offset = 0; offset <= bytes.Length; offset++)
        {
            var head = new Segment(bytes[..offset]);
            var tail = head.Append(ReadOnlyMemory<byte>.Empty).Append(bytes[offset..]);
            Verify(new ReadOnlySequence<byte>(head, 0, tail, tail.Memory.Length));
        }

        void Verify(ReadOnlySequence<byte> input)
        {
            Check(list.Deserialize(input));
            Check(array.Deserialize(input));
        }

        void Check(IReadOnlyList<DirectSpanDto>? items)
        {
            if (items is not { Count: 5 } || items[1] is not null ||
                items[2] is not { Flag: false } || items[2].Text != value.Text ||
                items[3] is not { Optional: true, Text: "" } ||
                items[4] is not { Text: "last", Optional: null, Tag: null, Status: null })
                throw new InvalidOperationException("A framed DTO was lost or parsed outside its boundary.");
            var first = items[0];
            if (first is not { Flag: true, Optional: false, Number: int.MinValue, Tag: "" } ||
                first.Text != value.Text || first.Id != value.Id || first.Code != value.Code ||
                first.Status != value.Status || BitConverter.DoubleToInt64Bits(first.Ratio) != NaNBits)
                throw new InvalidOperationException("The ordered collection item changed.");
        }
    }

    [Test]
    public void CollectionsShouldRejectMalformedItemsAndInvalidFrameLengths()
    {
        using var context = new SharpLinkRuntimeContextBuilder().Build();
        var codec = context.Codecs.GetCodec<List<DirectSpanDto>>();
        var valid = EncodeItem(context.Codecs.GetCodec<DirectSpanDto>(), new DirectSpanDto { Text = "" });
        byte[][] malformed =
        [
            [], [2], [0, 0], [1, 0],
            [1, 8, .. valid[6..]], // null required string
            [1, 14, 1, 0, 0, 0, 0, .. valid[6..]], // odd length
            [1, 14, 0xFE, 0xFF, 0xFF, 0xFF, 0],
            [1, 14, 0, 0, 0, 4, 0], // larger than the string limit
            [.. valid[..7], 2, .. valid[8..]], // Boolean
            [.. valid[..22], 41, 2, .. valid[23..]], // nullable Boolean
            [.. valid[..^1], 7, 0], // invalid key
            [.. valid[..^1], 8, 0], // duplicate null required field
            valid[..^1], [.. valid, 0]
        ];
        foreach (var body in malformed)
            Reject(Frame(valid, body, valid));

        var one = Frame(valid);
        Reject([.. one, 0]);
        Reject(one[..^1]);
        Reject([2, 255, 255, 255, 255, .. valid]);
        Reject([3, .. one[1..]]); // another item expected at end of input
        Reject([3, .. one[1..], 0, 0, 0]);

        void Reject(byte[] bytes)
        {
            try
            {
                _ = codec.Deserialize(new ReadOnlySequence<byte>(bytes));
            }
            catch (SharpLinkException exception) when (exception.Code == SharpLinkErrorCode.DataLoss)
            {
                return;
            }
            throw new InvalidOperationException($"Expected DataLoss for {Convert.ToHexString(bytes)}.");
        }
    }

    [Test]
    public void ValueItemsShouldUseTheSameConstructorAndSetterOrderAfterFallback()
    {
        using var context = new SharpLinkRuntimeContextBuilder().Build();
        var codec = context.Codecs.GetCodec<Memory<DirectSpanValue>>();
        byte[] ordered = [14, 2, 0, 0, 0, 65, 0, 19, 7, 0, 0, 0, 25, 1, 0];
        byte[] duplicate = [.. ordered[..^1], 25, 0, 0];
        var items = codec.Deserialize(new ReadOnlySequence<byte>(Frame(ordered, duplicate))).Span;
        if (items.Length != 2 ||
            items[0] is not { Text: "A", Number: 7, Flag: true, Order: 123 } ||
            items[1] is not { Text: "A", Number: 7, Flag: false, Order: 123 })
            throw new InvalidOperationException("Constructor and setter order must follow the DTO construction plan.");
    }

    [Test]
    public void LateTaggedFallbackShouldMaterializeLongStringsOnlyOnce()
    {
        using var context = new SharpLinkRuntimeContextBuilder().Build();
        var codec = context.Codecs.GetCodec<List<DirectSpanDto>>();
        var value = new DirectSpanDto { Text = new string('汉', 32 * 1024) };
        var ordered = EncodeItem(context.Codecs.GetCodec<DirectSpanDto>(), value);
        byte[] extended = [.. ordered[..^1], 81, 99, 0];
        var input = new ReadOnlySequence<byte>(Frame(extended));
        _ = codec.Deserialize(input);
        var start = GC.GetAllocatedBytesForCurrentThread();
        var result = codec.Deserialize(input);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        if (result is not { Count: 1 } || result[0].Text != value.Text ||
            allocated >= value.Text.Length * sizeof(char) * 2)
            throw new InvalidOperationException($"Unexpected fallback result or duplicate text allocation ({allocated} bytes).");
    }

    private static byte[] EncodeItem(IRpcCodec<DirectSpanDto> codec, DirectSpanDto value)
    {
        var writer = new ArrayBufferWriter<byte>();
        codec.Serialize(value, writer);
        return writer.WrittenSpan.ToArray();
    }

    private static byte[] Frame(params byte[][] items)
    {
        using var writer = new PooledByteBufferWriter();
        RpcGeneratedCodecWire.WriteCollectionCount(writer, items.Length, false);
        foreach (var item in items)
        {
            var token = RpcGeneratedCodecWire.BeginLength(writer);
            writer.Write(item);
            RpcGeneratedCodecWire.EndLength(writer, token);
        }
        return writer.WrittenSpan.ToArray();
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
public sealed class DirectSpanDto
{
    [RpcMember(1), RpcRequired] public string Text { get; set; } = "";
    [RpcMember(2)] public bool Flag { get; set; }
    [RpcMember(3)] public int Number { get; set; }
    [RpcMember(4)] public double Ratio { get; set; }
    [RpcMember(5)] public bool? Optional { get; set; }
    [RpcMember(6)] public string? Tag { get; set; }
    [RpcMember(7)] public Guid Id { get; set; }
    [RpcMember(8)] public SpanCode Code { get; set; }
    [RpcMember(9)] public SpanCode? Status { get; set; }
}

public enum SpanCode : short { Accepted = 301 }

[RpcSerializable]
public sealed class DirectSpanCollections
{
    [RpcMember(1)] public List<DirectSpanDto> Rows { get; set; } = [];
    [RpcMember(2)] public DirectSpanDto[] Array { get; set; } = [];
    [RpcMember(3)] public Memory<DirectSpanValue> Values { get; set; }
}

public struct DirectSpanValue(string text)
{
    private int _number;
    private bool _flag;

    [RpcMember(1)] public string Text { get; } = text;
    [RpcIgnore] public int Order { get; private set; } = 1;

    [RpcMember(2)]
    public int Number
    {
        get => _number;
        set { _number = value; Order = Order * 10 + 2; }
    }

    [RpcMember(3)]
    public bool Flag
    {
        get => _flag;
        set { _flag = value; Order = Order * 10 + 3; }
    }
}
