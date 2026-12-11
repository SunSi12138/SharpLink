namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    private sealed partial class StaticClusterRuntime
    {
        public SharpLinkEndpointSelectionPolicySnapshot GetEndpointSelectionPolicySnapshot()
            => _topology.GetEndpointSelectionPolicySnapshot();

        public void UpdateLoadBalancing(SharpLinkLoadBalancingStrategy strategy)
            => _topology.UpdateLoadBalancing(strategy);

        public void UpdateEndpointSelector(ISharpLinkEndpointSelector selector)
            => _topology.UpdateEndpointSelector(selector);
    }
}
