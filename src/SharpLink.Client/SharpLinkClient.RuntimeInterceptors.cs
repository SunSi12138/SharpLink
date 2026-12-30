namespace SharpLink.Client;

internal sealed partial class SharpLinkClient :
    ISharpLinkInterceptorReplacementControl,
    ISharpLinkTypedInterceptorRegistryProvider,
    IInterceptorRegistryOwner
{
    // Test-only handshake used to order lifecycle races without relying on lock waiter fairness.
    private Action? _replacementStateGateEnteredForTesting = null;

    SharpLinkRuntimeConfigurationUpdateResult ISharpLinkInterceptorReplacementControl.TryReplaceInterceptors(
        IEnumerable<ISharpLinkInterceptor> interceptors)
    {
        var result = TypedInterceptors.TryReplaceInterceptors(interceptors);
        // Enumeration can trigger collection. Only this invocation owns the
        // runtime strongly when the caller does not retain the endpoint.
        GC.KeepAlive(this);
        return result;
    }

    SharpLinkRuntimeConfigurationUpdateResult IInterceptorRegistryOwner.TryPublishInterceptorEdit(Action publish)
    {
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

                publish();
                return SharpLinkRuntimeConfigurationUpdateResult.Success();
            }
        }
    }
}
