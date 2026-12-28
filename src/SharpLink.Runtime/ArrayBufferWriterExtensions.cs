namespace SharpLink.Runtime;

internal static class RpcBufferWriterExtensions
{
    private static void WriteHeader(Span<byte> span, ProtocolV2FrameType frameType,
        ProtocolV2FrameFlags flags, ulong requestId)
        => ProtocolV3FrameWriter.WriteHeader(span, frameType, flags,
            RpcFramePriorityClassifier.Classify(frameType), 0, requestId);

    // The routing prefix immediately follows the fixed header for these requests.
    internal static PacketScope BeginPlainOneWay(this IRpcByteBufferWriter writer, ulong requestId,
        RpcRouteId routeId)
    {
        const int size = ProtocolV3Constants.HeaderBytes + ProtocolV3Constants.RequestPrefixBytes;
        var start = writer.WrittenCount;
        var span = writer.GetSpan(size)[..size];
        WriteHeader(span[..ProtocolV3Constants.HeaderBytes], ProtocolV2FrameType.Request,
            ProtocolV2FrameFlags.OneWay, requestId);
        var prefix = span[ProtocolV3Constants.HeaderBytes..];
        BinaryPrimitives.WriteUInt64LittleEndian(prefix, routeId.RawValue);
        writer.Advance(size);
        return new PacketScope(writer, new PacketToken(start));
    }

    extension(IRpcByteBufferWriter writer)
    {
        private PacketToken WriteHeaderCore(ProtocolV2FrameType frameType, ProtocolV2FrameFlags flags, ulong requestId)
        {
            var startOffset = writer.WrittenCount;

            var span = writer.GetSpan(ProtocolV3Constants.HeaderBytes)[..ProtocolV3Constants.HeaderBytes];
            WriteHeader(span, frameType, flags, requestId);

            writer.Advance(ProtocolV3Constants.HeaderBytes);
            return new PacketToken(startOffset);
        }

        public void WritePacket(ProtocolV2FrameType frameType, ProtocolV2FrameFlags flags, ulong requestId)
        {
            var span = writer.GetSpan(ProtocolV3Constants.HeaderBytes)[..ProtocolV3Constants.HeaderBytes];
            WriteHeader(span, frameType, flags, requestId);
            writer.Advance(ProtocolV3Constants.HeaderBytes);
        }

        public PacketScope BeginPacketScope(ProtocolV2FrameType frameType, ProtocolV2FrameFlags frameFlags, ulong requestId)
        {
            var token = writer.WriteHeaderCore(frameType, frameFlags, requestId);
            return new PacketScope(writer, token);
        }

        public PacketToken BeginPacket(ProtocolV2FrameType type, ProtocolV2FrameFlags flags, ulong requestId)
            => writer.WriteHeaderCore(type, flags, requestId);

        public void EndPacket(PacketToken token)
        {
            var bodyLength = writer.WrittenCount - token.StartOffset - ProtocolV3Constants.HeaderBytes;
            var span = writer.WrittenSpan;
            var lengthSlice = span.Slice(token.StartOffset + 4, sizeof(int));
            BinaryPrimitives.WriteInt32LittleEndian(lengthSlice, bodyLength);
        }
    }
}
