using C = SharpLink.Abstractions.ProtocolV2Capabilities;

namespace SharpLink.UnitTests.Protocol;

public sealed class PortableNegotiationTests
{
    private static ProtocolV2NegotiationPolicy Policy(RpcSessionRole role, bool strict = false) =>
        ProtocolV2ContractManifestNegotiation.CreateImplementedPolicy(
            8192, 2048, 4096, [], role: role, requirePortableWireProfile: strict);

    private static ProtocolV2HandshakeRequest Offer(ProtocolV2NegotiationPolicy policy) =>
        ProtocolV2Negotiator.CreateClientOffer(policy, C.ContractManifest, default);

    [Test]
    public void DefaultPolicyPreservesLegacyOffersAndSelectsExtensionsOnlyByIntersection()
    {
        var client = Policy(RpcSessionRole.Client);
        var server = Policy(RpcSessionRole.Server);
        var legacy = ProtocolV2NegotiationPolicy.Create(0, (C)0x7d, 8192, 2048, 4096, []);
        Check(client, server, C.DotNetExtensions);
        Check(client, legacy, C.None);
        Check(legacy, server, C.None);
        Check(Policy(RpcSessionRole.Client, true), server, C.PortableOnly);
        Check(Policy(RpcSessionRole.Client, true), Policy(RpcSessionRole.Server, true), C.PortableOnly);

        static void Check(ProtocolV2NegotiationPolicy dialer, ProtocolV2NegotiationPolicy listener, C profile)
        {
            var request = Offer(dialer);
            var negotiation = ProtocolV2Negotiator.NegotiateServer(request, listener);
            var result = ProtocolV2Negotiator.ValidateServerResponse(request, negotiation.Response, dialer);
            if (result.Capabilities != negotiation.Options.Capabilities ||
                (result.Capabilities & (C.PortableOnly | C.DotNetExtensions)) != profile ||
                request.RequiredCapabilities != (C.ContractManifest | (profile & C.PortableOnly)))
                throw new InvalidOperationException("Inconsistent profile selection.");
        }
    }

    [Test]
    public void StrictProfileRejectsDowngradeAndConflictingOffers()
    {
        var strict = Policy(RpcSessionRole.Client, true);
        var server = Policy(RpcSessionRole.Server);
        var request = Offer(strict);
        var response = ProtocolV2Negotiator.NegotiateServer(request, server).Response;
        var legacy = ProtocolV2NegotiationPolicy.Create(0, (C)0x7d, 8192, 2048, 4096, []);
        Reject(() => ProtocolV2Negotiator.NegotiateServer(request, legacy), SharpLinkErrorCode.Unimplemented);
        Reject(() => ProtocolV2Negotiator.NegotiateServer(Offer(legacy), Policy(RpcSessionRole.Server, true)),
            SharpLinkErrorCode.Unimplemented);
        Reject(() => ProtocolV2Negotiator.ValidateServerResponse(request,
            response with { NegotiatedCapabilities = response.NegotiatedCapabilities & ~C.PortableOnly }, strict));
        Reject(() => ProtocolV2Negotiator.NegotiateServer(
            request with { RequiredCapabilities = C.ContractManifest }, server));
        foreach (var bit in new[] { C.PeerBidirectionalRpc, C.DotNetExtensions })
            Reject(() => ProtocolV2Negotiator.NegotiateServer(
                request with { SupportedCapabilities = request.SupportedCapabilities | bit }, server));

        static void Reject(Action negotiate, SharpLinkErrorCode expected = SharpLinkErrorCode.ProtocolViolation)
        {
            try { negotiate(); }
            catch (SharpLinkException error) when (error.Code == expected) { return; }
            throw new InvalidOperationException($"Expected {expected}.");
        }
    }
}
