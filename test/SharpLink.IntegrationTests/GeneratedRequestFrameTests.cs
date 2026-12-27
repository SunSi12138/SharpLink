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
    public async Task OnlySmallGeneratedPlainOneWayRequestsUseSmallInitialStorage()
    {
        using var context = new SharpLinkRuntimeContextBuilder().Build();
        await using var session = new RpcSession(new StreamTransportConnection(new MemoryStream()),
            new RpcSessionCreationOptions(RpcSessionRole.Client, context));
        const ProtocolV2FrameFlags oneWay = ProtocolV2FrameFlags.OneWay;
        var codec = RequestCodec<IRequestFrameProbe_FixedAsync_Boolean_Int64>(context.Codecs);
        var request = new IRequestFrameProbe_FixedAsync_Boolean_Int64(true, 42);
        if (codec is not IRpcSizedCodec<IRequestFrameProbe_FixedAsync_Boolean_Int64> { CanExactSize: true } sized ||
            !sized.TryGetEncodedSize(request, out var size, out var snapshot) || size != 9 || snapshot is not null)
            throw new InvalidOperationException("The wire size must exclude CLR padding and require no snapshot.");

        const SharpLinkClient.StaticOneWayPath generated = SharpLinkClient.StaticOneWayPath.GeneratedPlain;
        if (!SharpLinkClient.CanSendSmallOneWay(codec, generated, false, null))
            throw new InvalidOperationException("The fixed request must qualify for a small writer.");
        var writer = SharpLinkClient.RentSmallOneWayWriter(session);
        using (writer.BeginPacketScope(ProtocolV2FrameType.Request, oneWay, 1))
        {
            writer.GetSpan(ProtocolV2Constants.RequestPrefixBytes)[..ProtocolV2Constants.RequestPrefixBytes].Clear();
            writer.Advance(ProtocolV2Constants.RequestPrefixBytes);
            codec.Serialize(request, writer);
        }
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
