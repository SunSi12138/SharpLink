namespace SharpLink.Server;

internal sealed partial class SharpLinkServer
{
    internal SharpLinkRuntimeConfigurationUpdateResult TryReplaceInterceptorsCore(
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

    private SharpLinkRuntimeConfigurationUpdateResult TryUpdateResponseCompressionPolicyCore(
        SharpLinkCompressionSendPolicy policy)
    {
        CompressionSendPolicySnapshot.Validate(policy);
        lock (_stateGate)
        {
            var state = CurrentState;
            if (_lifecycle.HasStopStarted || IsRuntimeConfigurationPublicationClosed(state))
                return LifecycleClosed($"Server state '{state}' does not accept response compression policy updates.");
            _responseCompressionPolicy.Update(policy);
            return SharpLinkRuntimeConfigurationUpdateResult.Success();
        }
    }

    private static bool IsRuntimeConfigurationPublicationClosed(ServerState state)
        => state is ServerState.Draining or ServerState.Stopped or ServerState.Faulted;

    private static SharpLinkRuntimeConfigurationUpdateResult LifecycleClosed(string message)
        => SharpLinkRuntimeConfigurationUpdateResult.Failure(
            SharpLinkRuntimeConfigurationUpdateFailureCode.LifecycleClosed,
            message);

    private static SharpLinkRuntimeConfigurationUpdateResult ModeConflict(string message)
        => SharpLinkRuntimeConfigurationUpdateResult.Failure(
            SharpLinkRuntimeConfigurationUpdateFailureCode.ModeConflict,
            message);

    private static SharpLinkRuntimeConfigurationUpdateResult PublicationConflict(string message)
        => SharpLinkRuntimeConfigurationUpdateResult.Failure(
            SharpLinkRuntimeConfigurationUpdateFailureCode.PublicationConflict,
            message);
}
