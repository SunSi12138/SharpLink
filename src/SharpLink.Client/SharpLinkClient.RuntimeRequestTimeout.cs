namespace SharpLink.Client;

internal sealed partial class SharpLinkClient : ISharpLinkClientRequestTimeoutControl
{
    private ClientRequestTimeoutGeneration? _requestTimeoutGeneration;

    public SharpLinkRequestTimeoutPolicySnapshot GetRequestTimeoutPolicySnapshot()
    {
        var current = CaptureRequestTimeoutGeneration();
        return new SharpLinkRequestTimeoutPolicySnapshot(
            current.Generation,
            current.Policy.Source switch
            {
                ClientRequestTimeoutSource.None => SharpLinkRequestTimeoutPolicySource.Disabled,
                ClientRequestTimeoutSource.Recommended => SharpLinkRequestTimeoutPolicySource.Recommended,
                ClientRequestTimeoutSource.Custom => SharpLinkRequestTimeoutPolicySource.Custom,
                _ => throw new InvalidOperationException("Unknown request-timeout policy source.")
            },
            current.Policy.TimeoutOrNull);
    }

    public void UpdateRequestTimeout(TimeSpan timeout)
        => ThrowIfRequestTimeoutPublicationRejected(TryUpdateRequestTimeoutCore(timeout));

    public void DisableRequestTimeout()
        => ThrowIfRequestTimeoutPublicationRejected(TryDisableRequestTimeoutCore());

    SharpLinkRuntimeConfigurationUpdateResult ISharpLinkClientRequestTimeoutControl.TryUpdateRequestTimeout(
        TimeSpan timeout)
        => TryUpdateRequestTimeoutCore(timeout);

    SharpLinkRuntimeConfigurationUpdateResult ISharpLinkClientRequestTimeoutControl.TryDisableRequestTimeout()
        => TryDisableRequestTimeoutCore();

    private static void ThrowIfRequestTimeoutPublicationRejected(SharpLinkRuntimeConfigurationUpdateResult result)
    {
        if (!result.Succeeded)
            throw new InvalidOperationException(result.Message ?? "Request-timeout policy publication was rejected.");
    }

    private ClientRequestTimeoutGeneration CaptureRequestTimeoutGeneration()
    {
        var current = Volatile.Read(ref _requestTimeoutGeneration);
        if (current is not null)
            return current;

        var initialPolicy = !_hasRequestTimeout
            ? ClientRequestTimeoutPolicy.Disabled
            : _requestTimeoutSource switch
            {
                ClientRequestTimeoutSource.Recommended =>
                    ClientRequestTimeoutPolicy.Recommended(_requestTimeoutValue),
                ClientRequestTimeoutSource.Custom =>
                    ClientRequestTimeoutPolicy.Custom(_requestTimeoutValue),
                _ => throw new InvalidOperationException(
                    "An enabled request timeout must have a configured source.")
            };
        var initial = new ClientRequestTimeoutGeneration(0, initialPolicy);
        return Interlocked.CompareExchange(ref _requestTimeoutGeneration, initial, null) ?? initial;
    }

    private sealed class ClientRequestTimeoutGeneration(
        ulong generation,
        ClientRequestTimeoutPolicy policy)
    {
        internal ulong Generation { get; } = generation;
        internal ClientRequestTimeoutPolicy Policy { get; } = policy;
    }
}
