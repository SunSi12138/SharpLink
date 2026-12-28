namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    internal sealed class StaticClusterTopologyState(
        SharpLinkLoadBalancingStrategy strategy,
        ISharpLinkEndpointSelector? selector,
        ILogger? logger = null)
        : EndpointTopologyState<StaticClientRuntimeEndpointState>(strategy, selector, logger)
    {
        public ClusterReadinessSnapshot PublishReadySnapshot(
            IReadOnlyList<StaticClientRuntimeEndpointState> endpoints)
            => PublishMembership(endpoints, force: false);

        public int Clear() => ClearMembership();
    }
}
