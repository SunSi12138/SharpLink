namespace SharpLink.Server;

internal sealed partial class SharpLinkServer : ISharpLinkServerResponseCompressionControl
{
    private readonly CompressionSendPolicyState _responseCompressionPolicy;

    SharpLinkRuntimeConfigurationUpdateResult ISharpLinkServerResponseCompressionControl.UpdateResponseCompressionPolicy(
        SharpLinkCompressionSendPolicy policy)
        => UpdateResponseCompressionPolicyCore(policy);
}
