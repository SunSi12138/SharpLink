namespace SharpLink.UnitTests.Protocol;

public partial class ProtocolV2Tests
{
    // The model types live in the test assembly. Check the actual product exports
    // by name so reintroducing a public copy in either assembly fails the test.
    private static IEnumerable<Type> GetWireExports()
    {
        foreach (var assembly in new[] { typeof(ProtocolV3Constants).Assembly, typeof(ProtocolV2FrameParser).Assembly })
            foreach (var type in assembly.GetExportedTypes())
                yield return type;
    }

    [Test]
    public void WireImplementationsStayInternalWhileTransportAndPeerContractsRemainVisible()
    {
        foreach (var type in GetWireExports())
        {
            Ensure(!type.Name.StartsWith("ProtocolV2", StringComparison.Ordinal) &&
                   !type.Name.StartsWith("ProtocolV3", StringComparison.Ordinal) &&
                   type.Name != nameof(PeerGoAwayFrame),
                $"Wire implementation exposed by {type.Assembly.GetName().Name}: {type.FullName}");
        }

        Ensure(typeof(SharpLinkProtocolOptions).IsVisible && typeof(RpcFramePriority).IsVisible &&
               typeof(IMultiLaneTransport).IsVisible && typeof(IVectoredWriteTransport).IsVisible &&
               typeof(IPeerSession).IsVisible && typeof(ISharpLinkPeerRegistry).IsVisible,
            "custom transport and peer implementations still need their public signatures");
    }

    [Test]
    public void PeerApplicationsUseGeneratedProxiesWithoutHandlingBoundRoutes()
    {
        var peer = typeof(IPeerSession);
        Ensure(peer.GetMethod(nameof(IPeerSession.GetProxy))?.IsGenericMethodDefinition == true &&
               peer.GetMethod(nameof(IPeerSession.InitiateGoAwayAsync)) is not null,
            "peer applications need typed service access and graceful shutdown");
        Ensure(peer.GetMethod(nameof(IRawPeerSession.InvokeRawAsync)) is null &&
               !typeof(IRawPeerSession).IsVisible && !typeof(RpcRouteId).IsVisible,
            "connection-local route handles and raw dispatch belong to the protocol implementation");
        foreach (var type in GetWireExports())
        {
            Ensure(type.Name != nameof(PeerInboundCallContext) && type.Name != nameof(PeerServiceHandler),
                $"Raw peer dispatch exposed by {type.Assembly.GetName().Name}: {type.FullName}");
        }
    }

    [Test]
    public void BothFrameReadersRejectLegacyMagicWithoutConsumingInput()
    {
        // A complete v2 Ping has a 15-byte header followed by its eight-byte timestamp.
        byte[] ping = [0x89, 8, 0, 0, 0, 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0];
        foreach (var input in new[] { new ReadOnlySequence<byte>(ping), CreateSegmented(ping, 1) })
        {
            foreach (var length in new[] { 1, 15, ping.Length })
            {
                var original = input.Slice(0, length);
                var buffer = original;
                var error = CaptureException(() => ProtocolV3FrameParser.TryReadFrame(ref buffer, Limits, out _, out _));
                Ensure(error is SharpLinkException { Code: SharpLinkErrorCode.Unimplemented } &&
                       buffer.Start.Equals(original.Start) && buffer.Length == original.Length,
                    "the v3 reader must reject a v2 peer as soon as the magic byte arrives");

                buffer = original;
                error = CaptureException(() => ProtocolV2FrameParser.TryReadFrame(ref buffer, Limits, out _, out _));
                Ensure(error is SharpLinkException { Code: SharpLinkErrorCode.Unimplemented } &&
                       buffer.Start.Equals(original.Start) && buffer.Length == original.Length,
                    "the session reader must reject the same peer before reading the payload");
            }
        }
    }
}
