using SharpLink.Sdk;
using System.Linq;
using System.Buffers.Binary;

namespace SharpLink.UnitTests.Runtime;

public sealed class Stack13FrameClearTests
{
    [Test]
    [Arguments(32)]
    [Arguments(1024)]
    [Arguments(65536)]
    public void FrameInitializationShouldTouchOnlyItsOwnSixteenBytes(int capacity)
    {
        using var writer = new PooledByteBufferWriter(capacity);
        writer.GetSpan(capacity).Fill(0xA5);
        writer.Advance(5);
        var token = ProtocolV2FrameWriter.BeginFrame(writer, ProtocolV2FrameType.Response, 0, ulong.MaxValue);
        Check(writer.WrittenCount == 5 + ProtocolV3Constants.HeaderBytes, "header committed length");
        Check(writer.WrittenSpan[..5].IndexOfAnyExcept((byte)0xA5) < 0, "prior bytes unchanged");
        Check(writer.GetSpan().IndexOfAnyExcept((byte)0xA5) < 0, "uncommitted tail must not be cleared");
        ProtocolV2FrameWriter.EndFrame(writer, token);
        var header = writer.WrittenSpan[5..];
        Check(header[0] == ProtocolV3Constants.Magic, "magic");
        Check(BinaryPrimitives.ReadInt32LittleEndian(header[4..]) == 0, "empty length");
        Check(header[1] == (byte)ProtocolV2FrameType.Response && header[2] == 0, "type and flags");
        Check(header[3] == (byte)RpcFramePriority.UnaryResponse, "response lane");
        Check(BinaryPrimitives.ReadUInt64LittleEndian(header[8..]) == ulong.MaxValue, "id");
    }

    [Test]
    public void ExactWriterLimitAndDisposedLeaseMustRemainEnforced()
    {
        using var pool = new SharpLinkBufferWriterPool(new BufferWriterPoolOptions());
        var writer = pool.Rent(ProtocolV3Constants.HeaderBytes);
        ProtocolV2FrameWriter.WriteEmptyFrame(writer, ProtocolV2FrameType.Cancel, 0, 9);
        Check(writer.WrittenCount == ProtocolV3Constants.HeaderBytes, "exact-size header");
        try { writer.GetSpan(1); throw new Exception("writer limit bypassed"); }
        catch (SharpLinkException exception) { Check(exception.Code == SharpLinkErrorCode.ResourceExhausted, "lease limit"); }
        pool.Return(writer);
        try { _ = writer.WrittenCount; throw new Exception("disposed lease exposed"); }
        catch (ObjectDisposedException) { }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
