namespace SharpLink.Client;

internal sealed partial class SharpLinkClient :
    ISharpLinkClientInterceptorReplacementControl,
    ISharpLinkTypedInterceptorRegistryProvider
{
    // Test-only handshake used to order lifecycle races without relying on lock waiter fairness.
    private Action? _replacementStateGateEnteredForTesting = null;

    SharpLinkRuntimeConfigurationUpdateResult ISharpLinkClientInterceptorReplacementControl.TryReplaceInterceptors(
        IEnumerable<ISharpLinkInterceptor> interceptors)
        => TryReplaceInterceptorsCore(interceptors);

    private SharpLinkRuntimeConfigurationUpdateResult TryReplaceInterceptorsCore(
        IEnumerable<ISharpLinkInterceptor> interceptors)
    {
        var candidate = CreateInterceptorSnapshot(interceptors);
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

                TypedInterceptors.Replace(candidate);
                return SharpLinkRuntimeConfigurationUpdateResult.Success();
            }
        }
    }

    private static SharpLinkInterceptorRegistration[] CreateInterceptorSnapshot(
        IEnumerable<ISharpLinkInterceptor> interceptors)
    {
        ArgumentNullException.ThrowIfNull(interceptors);
        return interceptors.Select(static interceptor => SharpLinkInterceptorRegistration.Around(
            interceptor ?? throw new ArgumentException("An interceptor cannot be null.", nameof(interceptors)))).ToArray();
    }
}
