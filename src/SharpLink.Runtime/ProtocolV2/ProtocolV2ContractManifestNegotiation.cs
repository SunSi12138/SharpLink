namespace SharpLink.Runtime;

internal static class ProtocolV2ContractManifestNegotiation
{
    internal static ProtocolV2NegotiationPolicy CreateImplementedPolicy(
        int maxFramePayloadBytes,
        int streamReceiveWindowBytes,
        int connectionReceiveWindowBytes,
        IReadOnlyList<SharpLinkCompressionProviderBinding> compressionProviders,
        bool enableSessionRefresh = true,
        bool enableVersionCoordination = false,
        bool enablePeerRpc = false)
    {
        ArgumentNullException.ThrowIfNull(compressionProviders);
        var capabilities = ProtocolV2Negotiator.AlwaysImplementedCapabilities |
                           ProtocolV2Capabilities.ContractManifest;
        if (enablePeerRpc)
            capabilities |= ProtocolV2Capabilities.PeerBidirectionalRpc;
        if (enableSessionRefresh)
            capabilities |= ProtocolV2Capabilities.SessionRefresh;
        if (enableVersionCoordination)
            capabilities |= ContractBindingWire.CoordinationCapability | ContractBindingWire.TargetDeclarationCapability |
                ContractBindingWire.OfferAdmissionCapability | ContractBindingWire.PolicyDeferralCapability;
        if (compressionProviders.Count != 0)
            capabilities |= ProtocolV2Capabilities.Compression;
        return ProtocolV2NegotiationPolicy.Create(
            ProtocolV3Constants.MinorVersion,
            capabilities,
            maxFramePayloadBytes,
            streamReceiveWindowBytes,
            connectionReceiveWindowBytes,
            compressionProviders);
    }
}
