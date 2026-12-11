namespace SharpLink.Client;

internal sealed partial class SharpLinkClient :
    ISharpLinkClientInterceptorReplacementControl,
    ISharpLinkTypedInterceptorRegistryProvider
{
    // Test-only handshake used to order lifecycle races without relying on lock waiter fairness.
    private Action? _replacementStateGateEnteredForTesting = null;

    public void ReplaceInterceptors(IEnumerable<ISharpLinkClientInterceptor> interceptors)
    {
        var result = TryReplaceInterceptorsCore(interceptors);
        if (!result.Succeeded)
            throw new InvalidOperationException(result.Message ?? "Runtime interceptor replacement was rejected.");
    }

    SharpLinkRuntimeConfigurationUpdateResult ISharpLinkClientInterceptorReplacementControl.TryReplaceInterceptors(
        IEnumerable<ISharpLinkClientInterceptor> interceptors)
        => TryReplaceInterceptorsCore(interceptors);

    private SharpLinkRuntimeConfigurationUpdateResult TryReplaceInterceptorsCore(
        IEnumerable<ISharpLinkClientInterceptor> interceptors)
    {
        var candidate = ClientInterceptorGeneration.Create(CreateInterceptorSnapshot(interceptors));
        lock (_stateGate)
        {
            Volatile.Read(ref _replacementStateGateEnteredForTesting)?.Invoke();
            lock (_readinessGate)
            {
                var state = DialPhase;
                var lifecycle = LifecycleState;
                // An explicitly failed first dial did not start the local lifecycle. Keep the original
                // replacement boundary there; a Running client's transient reconnect fault is different.
                if (Volatile.Read(ref _stopStarted) != 0 ||
                    lifecycle is SharpLinkClientLifecycleState.Draining or
                        SharpLinkClientLifecycleState.Stopped or SharpLinkClientLifecycleState.Faulted ||
                    (lifecycle == SharpLinkClientLifecycleState.Created && state == ClientDialPhase.Faulted))
                {
                    return LifecycleClosed($"Client state '{state}' does not accept runtime interceptor replacement.");
                }

                Volatile.Write(ref _clientInterceptorGeneration, candidate);
                return SharpLinkRuntimeConfigurationUpdateResult.Success();
            }
        }
    }

    private static ISharpLinkClientInterceptor[] CreateInterceptorSnapshot(
        IEnumerable<ISharpLinkClientInterceptor> interceptors)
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
        return candidate.Length == 0 ? Array.Empty<ISharpLinkClientInterceptor>() : candidate;
    }
}
