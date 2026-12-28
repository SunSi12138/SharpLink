using SharpLink.Sdk;
using System.Linq;

namespace SharpLink.UnitTests.Runtime;

public sealed class Stack13NullableClearTests
{
    [Test]
    [Arguments(32)]
    [Arguments(1024)]
    [Arguments(65536)]
    public void NullCodecsShouldZeroCanonicalBytesAndLeaveUnusedCapacityAlone(int capacity)
    {
        using var writer = new PooledByteBufferWriter(capacity);
        double? d = null;
        float? f = null;
        Guid? g = null;
        writer.GetSpan(capacity).Fill(0xA5);
        NullableDoubleCodec.Instance.Serialize(in d, writer);
        Check(writer.WrittenCount == 9 && writer.WrittenSpan.IndexOfAnyExcept((byte)0) < 0, "canonical double null");
        Check(writer.GetSpan().IndexOfAnyExcept((byte)0xA5) < 0, "double tail");
        writer.Clear(); writer.GetSpan(capacity).Fill(0xA5);
        NullableFloatCodec.Instance.Serialize(in f, writer);
        Check(writer.WrittenCount == 5 && writer.WrittenSpan.IndexOfAnyExcept((byte)0) < 0, "canonical float null");
        Check(writer.GetSpan().IndexOfAnyExcept((byte)0xA5) < 0, "float tail");
        writer.Clear(); writer.GetSpan(capacity).Fill(0xA5);
        NullableGuidCodec.Instance.Serialize(in g, writer);
        Check(writer.WrittenCount == 17 && writer.WrittenSpan.IndexOfAnyExcept((byte)0) < 0, "canonical guid null");
        Check(writer.GetSpan().IndexOfAnyExcept((byte)0xA5) < 0, "guid tail");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
