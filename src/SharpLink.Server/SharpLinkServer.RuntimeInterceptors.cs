namespace SharpLink.Server;

internal sealed partial class SharpLinkServer :
    ISharpLinkServerInterceptorReplacementControl,
    ISharpLinkTypedInterceptorRegistryProvider
{
    // Test-only handshake used to order lifecycle races without relying on lock waiter fairness.
    private Action? _replacementStateGateEnteredForTesting = null;

    SharpLinkRuntimeConfigurationUpdateResult ISharpLinkServerInterceptorReplacementControl.TryReplaceInterceptors(
        IEnumerable<ISharpLinkInterceptor> interceptors)
        => TryReplaceInterceptorsCore(interceptors);

    private SharpLinkRuntimeConfigurationUpdateResult TryReplaceInterceptorsCore(
        IEnumerable<ISharpLinkInterceptor> interceptors)
    {
        var candidate = CreateInterceptorSnapshot(interceptors);
        lock (_stateGate)
        {
            Volatile.Read(ref _replacementStateGateEnteredForTesting)?.Invoke();
            var state = CurrentState;
            if (_lifecycle.HasStopStarted || IsRuntimeConfigurationPublicationClosed(state))
                return LifecycleClosed($"Server state '{state}' does not accept runtime interceptor replacement.");

            TypedInterceptors.Replace(candidate);
            return SharpLinkRuntimeConfigurationUpdateResult.Success();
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
