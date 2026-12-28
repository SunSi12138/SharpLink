namespace SharpLink.Client;

internal sealed partial class SharpLinkClient : ISharpLinkClientEndpointSelectionControl
{
    bool ISharpLinkClientEndpointSelectionControl.TryGetEndpointSelectionPolicySnapshot(
        out SharpLinkEndpointSelectionPolicySnapshot snapshot)
    {
        var cluster = _cluster;
        if (cluster is null)
        {
            snapshot = default;
            return false;
        }

        snapshot = cluster.GetEndpointSelectionPolicySnapshot();
        return true;
    }

    SharpLinkRuntimeConfigurationUpdateResult ISharpLinkClientEndpointSelectionControl.UpdateLoadBalancing(
        SharpLinkLoadBalancingStrategy strategy)
        => UpdateLoadBalancingCore(strategy);

    SharpLinkRuntimeConfigurationUpdateResult ISharpLinkClientEndpointSelectionControl.UpdateEndpointSelector(
        ISharpLinkEndpointSelector selector)
        => UpdateEndpointSelectorCore(selector);

    private SharpLinkRuntimeConfigurationUpdateResult UpdateLoadBalancingCore(
        SharpLinkLoadBalancingStrategy strategy)
    {
        if (!Enum.IsDefined(strategy))
            throw new ArgumentOutOfRangeException(nameof(strategy));

        lock (_stateGate)
        {
            var state = DialPhase;
            if (IsRuntimeConfigurationPublicationClosed(state))
                return LifecycleClosed($"Endpoint selection policy cannot be updated while the client is {state}.");
            if (_cluster is null)
                return ModeConflict("Fixed-endpoint clients do not support endpoint-selection policy updates.");

            _cluster.UpdateLoadBalancing(strategy);
            return SharpLinkRuntimeConfigurationUpdateResult.Success();
        }
    }

    private SharpLinkRuntimeConfigurationUpdateResult UpdateEndpointSelectorCore(
        ISharpLinkEndpointSelector selector)
    {
        ArgumentNullException.ThrowIfNull(selector);

        lock (_stateGate)
        {
            var state = DialPhase;
            if (IsRuntimeConfigurationPublicationClosed(state))
                return LifecycleClosed($"Endpoint selection policy cannot be updated while the client is {state}.");
            if (_cluster is null)
                return ModeConflict("Fixed-endpoint clients do not support endpoint-selection policy updates.");

            _cluster.UpdateEndpointSelector(selector);
            return SharpLinkRuntimeConfigurationUpdateResult.Success();
        }
    }
}
