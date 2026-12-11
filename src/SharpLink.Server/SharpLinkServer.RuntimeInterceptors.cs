namespace SharpLink.Server;

internal sealed partial class SharpLinkServer :
    ISharpLinkServerInterceptorReplacementControl,
    ISharpLinkTypedInterceptorRegistryProvider
{
    // Test-only handshake used to order lifecycle races without relying on lock waiter fairness.
    private Action? _replacementStateGateEnteredForTesting = null;

    public void ReplaceInterceptors(IEnumerable<ISharpLinkServerInterceptor> interceptors)
    {
        var result = TryReplaceInterceptorsCore(interceptors);
        if (!result.Succeeded)
            throw new InvalidOperationException(result.Message ?? "Runtime interceptor replacement was rejected.");
    }

    SharpLinkRuntimeConfigurationUpdateResult ISharpLinkServerInterceptorReplacementControl.TryReplaceInterceptors(
        IEnumerable<ISharpLinkServerInterceptor> interceptors)
        => TryReplaceInterceptorsCore(interceptors);

    private SharpLinkRuntimeConfigurationUpdateResult TryReplaceInterceptorsCore(
        IEnumerable<ISharpLinkServerInterceptor> interceptors)
    {
        var candidate = ServerInterceptorGeneration.Create(CreateInterceptorSnapshot(interceptors));
        lock (_stateGate)
        {
            Volatile.Read(ref _replacementStateGateEnteredForTesting)?.Invoke();
            var state = CurrentState;
            if (_lifecycle.HasStopStarted || IsRuntimeConfigurationPublicationClosed(state))
                return LifecycleClosed($"Server state '{state}' does not accept runtime interceptor replacement.");

            Volatile.Write(ref _serverInterceptorGeneration, candidate);
            return SharpLinkRuntimeConfigurationUpdateResult.Success();
        }
    }

    private static ISharpLinkServerInterceptor[] CreateInterceptorSnapshot(
        IEnumerable<ISharpLinkServerInterceptor> interceptors)
    {
        ArgumentNullException.ThrowIfNull(interceptors);
        var candidate = interceptors.ToArray();
        for (var index = 0; index < candidate.Length; index++)
        {
            if (candidate[index] is null)
            {
                throw new ArgumentException(
                    "The interceptor sequence cannot contain null elements.",
                    nameof(interceptors));
            }
        }
        return candidate.Length == 0 ? Array.Empty<ISharpLinkServerInterceptor>() : candidate;
    }
}
