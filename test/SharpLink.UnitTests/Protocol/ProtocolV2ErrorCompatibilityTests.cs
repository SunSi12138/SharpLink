using System.Buffers.Binary;

namespace SharpLink.UnitTests.Protocol;

public class ProtocolV2ErrorCompatibilityTests
{
    [Test]
    [Arguments((ushort)2)]
    [Arguments((ushort)3)]
    [Arguments((ushort)4)]
    [Arguments((ushort)5)]
    public async Task RejectLegacyOffersAndResponsesBeforeReadingTheirPayloads(ushort legacyMinor)
    {
        foreach (var type in new[] { ProtocolV2FrameType.HandshakeRequest, ProtocolV2FrameType.HandshakeResponse })
        {
            var frame = LegacyHandshake(type, legacyMinor);
            foreach (var length in new[] { 1, ProtocolV2Constants.HeaderBytes, frame.Length })
            {
                var buffer = new ReadOnlySequence<byte>(frame.AsMemory(0, length));
                var start = buffer.Start;
                try
                {
                    ProtocolV2FrameParser.TryReadFrame(ref buffer, new(), out _, out _);
                    throw new InvalidOperationException("The session parser accepted a v2 prefix.");
                }
                catch (SharpLinkException error)
                {
                    await Assert.That(error.Code).IsEqualTo(SharpLinkErrorCode.Unimplemented);
                }
                await Assert.That(buffer.Start.Equals(start) && buffer.Length == length).IsTrue();
            }
        }
    }

    internal static byte[] LegacyHandshake(ProtocolV2FrameType type, ushort minor)
    {
        // Freeze the old 15-byte envelope independently of the current frame writer.
        var request = type == ProtocolV2FrameType.HandshakeRequest;
        var frame = new byte[ProtocolV2Constants.HeaderBytes + (request ? 41 : 23)];
        var body = frame.AsSpan(ProtocolV2Constants.HeaderBytes);
        frame[0] = ProtocolV2Constants.Magic;
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(1), body.Length);
        frame[5] = (byte)type;
        BinaryPrimitives.WriteUInt16LittleEndian(body, minor);
        var limits = body[(request ? 18 : 10)..];
        BinaryPrimitives.WriteInt32LittleEndian(limits, 4 * 1024 * 1024);
        BinaryPrimitives.WriteInt32LittleEndian(limits[4..], 1024 * 1024);
        BinaryPrimitives.WriteInt32LittleEndian(limits[8..], 16 * 1024 * 1024);
        return frame;
    }
}
