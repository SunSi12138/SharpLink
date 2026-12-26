using System.Reflection;

namespace SharpLink.IntegrationTests;

[RpcContract]
public interface IRequestFrameProbe : IService
{
    [Oneway, NonCancellable]
    ValueTask MixAsync(int tag, string text);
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

    private static IRpcCodec<T> RequestCodec<T>(IRpcCodecProvider codecs)
    {
        var type = typeof(T).Assembly.DefinedTypes.Single(
            static candidate => typeof(IRpcGeneratedUnaryClientRequest<T>).IsAssignableFrom(candidate));
        return (IRpcCodec<T>)type.GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic)
            .Single().Invoke([codecs]);
    }
}
