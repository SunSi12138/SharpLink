namespace SharpLink.Server;

internal sealed partial class SharpLinkServer : ISharpLinkServerResponseCompressionControl
{
    private readonly CompressionSendPolicyState _responseCompressionPolicy;

    public void UpdateResponseCompressionPolicy(SharpLinkCompressionSendPolicy policy)
    {
        var result = TryUpdateResponseCompressionPolicyCore(policy);
        if (!result.Succeeded)
            throw new InvalidOperationException(result.Message ?? "Response compression policy publication was rejected.");
    }

    SharpLinkRuntimeConfigurationUpdateResult ISharpLinkServerResponseCompressionControl.TryUpdateResponseCompressionPolicy(
        SharpLinkCompressionSendPolicy policy)
        => TryUpdateResponseCompressionPolicyCore(policy);
}
