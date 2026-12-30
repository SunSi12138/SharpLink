namespace SharpLink.Server;

internal sealed partial class SharpLinkServer :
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
            var state = CurrentState;
            if (_lifecycle.HasStopStarted || IsRuntimeConfigurationPublicationClosed(state))
                return LifecycleClosed($"Server state '{state}' does not accept runtime interceptor replacement.");

            publish();
            return SharpLinkRuntimeConfigurationUpdateResult.Success();
        }
    }
}
