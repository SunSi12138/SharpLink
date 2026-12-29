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
        bool enablePeerRpc = false,
        RpcSessionRole role = RpcSessionRole.Client,
        bool requirePortableWireProfile = false,
        bool enableBootstrapBindWindow = false)
    {
        ArgumentNullException.ThrowIfNull(compressionProviders);
        var capabilities = ProtocolV2Negotiator.AlwaysImplementedCapabilities |
                           ProtocolV2Capabilities.SchemaEnumMembers |
                           ProtocolV2Capabilities.ContractManifest |
                           ProtocolV2Capabilities.GoAwayRequestBound;
        if (requirePortableWireProfile && enablePeerRpc)
            throw new InvalidOperationException("PortableOnly cannot be combined with reverse RPC.");
        // The listener can serve either profile, but a dialer makes one unambiguous offer.
        if (!requirePortableWireProfile)
            capabilities |= ProtocolV2Capabilities.DotNetExtensions;
        if (role == RpcSessionRole.Server || requirePortableWireProfile)
            capabilities |= ProtocolV2Capabilities.PortableOnly;
        if (enablePeerRpc)
            capabilities |= ProtocolV2Capabilities.PeerBidirectionalRpc;
        if (enableBootstrapBindWindow && !enablePeerRpc)
            capabilities |= ProtocolV2Capabilities.BootstrapBindWindow;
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
