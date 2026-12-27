using System.Reflection;

namespace SharpLink.IntegrationTests;

[RpcContract]
public interface IRequestFrameProbe : IService
{
    [Oneway, NonCancellable]
    ValueTask MixAsync(int tag, string text);

    [Oneway, NonCancellable]
    ValueTask FixedAsync(bool enabled, long sequence);

    [Oneway, NonCancellable]
    ValueTask LargeAsync(long a, long b, long c, long d, byte extra);
}

public sealed class GeneratedRequestFrameTests
{
    [Test]
    public void ComplexArgumentLengthCanStartAtTheEndOfTheCurrentBuffer()
    {
        using var context = new SharpLinkRuntimeContextBuilder().Build();
        var codec = RequestCodec<IRequestFrameProbe_MixAsync_Int32_String>(context.Codecs);
        var request = new IRequestFrameProbe_MixAsync_Int32_String(7, "next slab");
        for (var remaining = 0; remaining <= sizeof(int); remaining++)
        {
            using var writer = new PooledByteBufferWriter(64);
            var start = writer.Capacity - sizeof(int) - remaining;
            writer.GetSpan(start)[..start].Clear();
            writer.Advance(start);

            codec.Serialize(request, writer);

            var payload = writer.WrittenMemory[start..];
            var length = BinaryPrimitives.ReadInt32LittleEndian(payload.Span[sizeof(int)..]);
            var decoded = codec.Deserialize(new ReadOnlySequence<byte>(payload));
            if (length != payload.Length - 2 * sizeof(int) || decoded.Tag != request.Tag || decoded.Text != request.Text)
                throw new InvalidOperationException("Growth must preserve the fixed field and backfill the new length prefix.");
        }
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(1024)]
    public void PlainOneWayMatchesTheRegularPacketLayoutAcrossGrowth(int payloadBytes)
    {
        const ulong requestId = 0xFEDCBA9876543210;
        const long token = 0x0102030405060708;
        const long method = long.MinValue + 42;
        using var expected = new PooledByteBufferWriter(16);
        using var actual = new PooledByteBufferWriter(16);
        // A nonzero offset catches length backfills that overwrite a previous frame.
        expected.WritePacket(ProtocolV2FrameType.Ping, ProtocolV2FrameFlags.None, 1);
        actual.WritePacket(ProtocolV2FrameType.Ping, ProtocolV2FrameFlags.None, 1);
        using (expected.BeginPacketScope(ProtocolV2FrameType.Request, ProtocolV2FrameFlags.OneWay, requestId))
        {
            var prefix = expected.GetSpan(ProtocolV2Constants.RequestPrefixBytes);
            BinaryPrimitives.WriteInt64LittleEndian(prefix, token);
            BinaryPrimitives.WriteInt64LittleEndian(prefix[sizeof(long)..], method);
            expected.Advance(ProtocolV2Constants.RequestPrefixBytes);
            WritePayload(expected, payloadBytes);
        }
        using (actual.BeginPlainOneWay(requestId, token, method))
            WritePayload(actual, payloadBytes);

        if (!expected.WrittenSpan.SequenceEqual(actual.WrittenSpan))
            throw new InvalidOperationException("The complete OneWay frame must match the regular packet layout.");

        static void WritePayload(PooledByteBufferWriter writer, int count)
        {
            writer.GetSpan(count)[..count].Fill(0xA5);
            writer.Advance(count);
        }
    }

    [Test]
    public async Task OnlySmallGeneratedPlainOneWayRequestsUseSmallInitialStorage()
    {
        using var context = new SharpLinkRuntimeContextBuilder().Build();
        await using var session = new RpcSession(new StreamTransportConnection(new MemoryStream()),
            new RpcSessionCreationOptions(RpcSessionRole.Client, context));
        var codec = RequestCodec<IRequestFrameProbe_FixedAsync_Boolean_Int64>(context.Codecs);
        var request = new IRequestFrameProbe_FixedAsync_Boolean_Int64(true, 42);
        if (codec is not IRpcSizedCodec<IRequestFrameProbe_FixedAsync_Boolean_Int64> { CanExactSize: true } sized ||
            !sized.TryGetEncodedSize(request, out var size, out var snapshot) || size != 9 || snapshot is not null)
            throw new InvalidOperationException("The wire size must exclude CLR padding and require no snapshot.");

        const SharpLinkClient.StaticOneWayPath generated = SharpLinkClient.StaticOneWayPath.GeneratedPlain;
        if (!SharpLinkClient.CanSendSmallOneWay(codec, generated, false, null))
            throw new InvalidOperationException("The fixed request must qualify for a small writer.");
        var writer = SharpLinkClient.RentSmallOneWayWriter(session);
        using (writer.BeginPlainOneWay(1, 2, 3))
            codec.Serialize(request, writer);
        if (writer.Capacity != 64 || writer.WrittenCount != ProtocolV2Constants.HeaderBytes +
            ProtocolV2Constants.RequestPrefixBytes + size)
            throw new InvalidOperationException("A fixed small request should fit in the first 64-byte slab.");
        context.Buffers.Return(writer);

        var mixed = RequestCodec<IRequestFrameProbe_MixAsync_Int32_String>(context.Codecs);
        var large = RequestCodec<IRequestFrameProbe_LargeAsync_Int64_Int64_Int64_Int64_Byte>(context.Codecs);
        var metadata = new SharpLinkMetadata(new KeyValuePair<string, string>("label", "normal"));
        if (SharpLinkClient.CanSendSmallOneWay(mixed, generated, false, null) ||
            SharpLinkClient.CanSendSmallOneWay(large, generated, false, null) ||
            SharpLinkClient.CanSendSmallOneWay(codec, generated, false, metadata) ||
            SharpLinkClient.CanSendSmallOneWay(codec, generated, true, null) ||
            SharpLinkClient.CanSendSmallOneWay(codec, SharpLinkClient.StaticOneWayPath.SingleInput, false, null) ||
            SharpLinkClient.CanSendSmallOneWay(codec, SharpLinkClient.StaticOneWayPath.None, false, null))
            throw new InvalidOperationException("Only small, untimed generated OneWay requests without metadata qualify.");

        using (var normal = session.RentFrameWriter())
        {
            if (normal.Capacity < context.Buffers.InitialCapacity || normal.WrittenCount != 0)
                throw new InvalidOperationException("A normal lease must restore the configured initial capacity.");
        }

        if (!SharpLinkClient.CanSendSmallOneWay(RpcEmptyRequestCodec.Instance, generated, false, null))
            throw new InvalidOperationException("The built-in empty request must qualify.");
        using var empty = SharpLinkClient.RentSmallOneWayWriter(session);
        if (empty.Capacity != 64)
            throw new InvalidOperationException("An empty request must qualify without invoking user code.");
        _ = empty.GetSpan(2048);
        try
        {
            _ = empty.GetSpan(ProtocolV2Constants.HeaderBytes + session.NegotiatedMaxFramePayloadBytes + 1);
            throw new InvalidOperationException("Growth must still respect the negotiated frame limit.");
        }
        catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.ResourceExhausted) { }
    }

    private static IRpcCodec<T> RequestCodec<T>(IRpcCodecProvider codecs)
    {
        var type = typeof(T).Assembly.DefinedTypes.Single(
            static candidate => typeof(IRpcGeneratedUnaryClientRequest<T>).IsAssignableFrom(candidate));
        return (IRpcCodec<T>)type.GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic)
            .Single().Invoke([codecs]);
    }
}
