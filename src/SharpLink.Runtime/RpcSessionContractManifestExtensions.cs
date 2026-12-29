namespace SharpLink.Runtime;

internal static class RpcSessionContractManifestExtensions
{
    extension(RpcSession session)
    {
        internal void SendContractManifest(ProtocolV2ContractManifest manifest)
            => session.SendPacket(EncodeContractManifest(session, manifest));

        internal ValueTask SendContractManifestWithBackpressureAsync(
            ProtocolV2ContractManifest manifest, CancellationToken ct)
            => session.SendPacketWithBackpressureAsync(EncodeContractManifest(session, manifest), ct);
    }

    private static IRpcByteBufferWriter EncodeContractManifest(RpcSession session, ProtocolV2ContractManifest manifest)
    {
        var writer = session.RentFrameWriter();
        try
        {
            using (writer.BeginPacketScope(ProtocolV2FrameType.ContractManifest, ProtocolV2FrameFlags.None, 0))
                ProtocolV2ContractManifestCodec.Write(writer, manifest, session.RuntimeContext.Protocol);
            return writer;
        }
        catch
        {
            session.RuntimeContext.Buffers.Return(writer);
            throw;
        }
    }
}
