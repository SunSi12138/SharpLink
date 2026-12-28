namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    /// <summary>Publishes a single immutable selection generation for each ready membership change.</summary>
    internal class EndpointTopologyState<TEndpoint> where TEndpoint : EndpointStateBase
    {
        private readonly EndpointSelectionPolicyState _selectionPolicy;
        private readonly ILogger? _logger;
        private EndpointSelectionSnapshot<TEndpoint> _selectionSnapshot = EndpointSelectionSnapshot<TEndpoint>.Empty;
        private int _roundRobinCursor;
        private int _leastPendingCursor;

        protected EndpointTopologyState(
            SharpLinkLoadBalancingStrategy strategy,
            ISharpLinkEndpointSelector? selector,
            ILogger? logger = null)
        {
            _selectionPolicy = new EndpointSelectionPolicyState(strategy, selector);
            _logger = logger;
        }

        public int ReadyEndpointCount => SelectionSnapshot.Endpoints.Length;

        public int ReadyConnectionCount
        {
            get
            {
                var endpoints = SelectionSnapshot.Endpoints;
                var count = 0;
                for (var index = 0; index < endpoints.Length; index++)
                    count += endpoints[index].ReadyConnections.Length;
                return count;
            }
        }

        public EndpointSelectionSnapshot<TEndpoint> SelectionSnapshot
            => Volatile.Read(ref _selectionSnapshot);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public EndpointSelectionPolicyGeneration CaptureSelectionPolicy()
            => _selectionPolicy.Capture();

        public SharpLinkEndpointSelectionPolicySnapshot GetEndpointSelectionPolicySnapshot()
            => _selectionPolicy.GetSnapshot();

        public void UpdateLoadBalancing(SharpLinkLoadBalancingStrategy strategy)
            => _selectionPolicy.PublishBuiltIn(strategy);

        public void UpdateEndpointSelector(ISharpLinkEndpointSelector selector)
            => _selectionPolicy.PublishCustom(selector);

        protected ClusterReadinessSnapshot PublishMembership(
            IReadOnlyList<TEndpoint> endpointStates, bool force)
        {
            ArgumentNullException.ThrowIfNull(endpointStates);
            var ready = new List<TEndpoint>(endpointStates.Count);
            var readyConnections = 0;
            for (var index = 0; index < endpointStates.Count; index++)
            {
                var endpoint = endpointStates[index];
                var endpointReadyConnections = endpoint.ReadyConnections.Length;
                if (endpointReadyConnections == 0)
                    continue;

                ready.Add(endpoint);
                readyConnections += endpointReadyConnections;
            }

            var endpoints = ready.ToArray();
            var existing = SelectionSnapshot.Endpoints;
            var changed = force || !HasSameMembership(existing, endpoints);
            if (changed)
            {
                var candidates = new SharpLinkEndpointCandidate[endpoints.Length];
                for (var index = 0; index < endpoints.Length; index++)
                {
                    candidates[index] = endpoints[index].Candidate;
                }
                Volatile.Write(ref _selectionSnapshot, new EndpointSelectionSnapshot<TEndpoint>(endpoints, candidates));
            }

            return new ClusterReadinessSnapshot(
                ActiveEndpoints: endpointStates.Count,
                ReadyEndpoints: endpoints.Length,
                ReadyConnections: readyConnections,
                ReadyEndpointDelta: endpoints.Length - existing.Length,
                MembershipChanged: changed);
        }

        protected int ClearMembership()
        {
            var previousReadyEndpointCount = SelectionSnapshot.Endpoints.Length;
            Volatile.Write(ref _selectionSnapshot, EndpointSelectionSnapshot<TEndpoint>.Empty);
            return previousReadyEndpointCount;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int SelectEndpoint(EndpointSelectionSnapshot<TEndpoint> snapshot, ulong excluded)
            => SelectEndpoint(snapshot, _selectionPolicy.Capture(), excluded);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int SelectEndpoint(
            EndpointSelectionSnapshot<TEndpoint> snapshot,
            EndpointSelectionPolicyGeneration policy,
            ulong excluded)
        {
            var endpoints = snapshot.Endpoints;
            var availableCount = 0;
            for (var index = 0; index < endpoints.Length; index++)
                availableCount += (excluded & (1UL << index)) == 0 ? 1 : 0;
            if (availableCount == 0)
                return -1;
            if (availableCount == 1 && !policy.HasCustomSelector)
            {
                for (var index = 0; index < endpoints.Length; index++)
                    if ((excluded & (1UL << index)) == 0)
                        return index;
            }
            if (policy.Selector is { } selector)
                return SelectCustomEndpoint(snapshot.Candidates, excluded, selector);
            return policy.Strategy switch
            {
                SharpLinkLoadBalancingStrategy.Random => SelectRandom(endpoints.Length, excluded, availableCount),
                SharpLinkLoadBalancingStrategy.RoundRobin => EndpointSelectionKernel.SelectRoundRobinIndex(
                    ref _roundRobinCursor, endpoints.Length, excluded),
                SharpLinkLoadBalancingStrategy.LeastPending => SelectLeastPending(endpoints, excluded),
                _ => SelectPowerOfTwo(endpoints, excluded, availableCount)
            };
        }

        private int SelectCustomEndpoint(
            SharpLinkEndpointCandidate[] candidates,
            ulong excluded,
            ISharpLinkEndpointSelector selector)
        {
            try
            {
                return selector.Select(new SharpLinkEndpointSelectionContext(candidates, excluded));
            }
            catch (Exception exception)
            {
                _logger?.LogError(exception, "SharpLink endpoint selector failed.");
                throw new SharpLinkException(
                    SharpLinkErrorCode.FailedPrecondition,
                    "The endpoint selector failed.",
                    exception);
            }
        }

        private int SelectPowerOfTwo(
            TEndpoint[] endpoints,
            ulong excluded,
            int availableCount)
        {
            var first = SelectRandom(endpoints.Length, excluded, availableCount);
            var second = SelectRandom(endpoints.Length, excluded | (1UL << first), availableCount - 1);
            if (second < 0)
                return first;
            return EndpointSelectionKernel.SelectByNormalizedLoad(
                first, endpoints[first].ReadyConnections, second, endpoints[second].ReadyConnections);
        }

        private static int SelectRandom(int length, ulong excluded, int availableCount)
            => availableCount <= 0
                ? -1
                : EndpointSelectionKernel.SelectRandomIndex(
                    length,
                    excluded,
                    availableCount,
                    Random.Shared.Next(availableCount));

        private int SelectLeastPending(TEndpoint[] endpoints, ulong excluded)
        {
            var start = unchecked((uint)Interlocked.Increment(ref _leastPendingCursor));
            var selected = -1;
            for (var offset = 0; offset < endpoints.Length; offset++)
            {
                var index = (int)((start + (uint)offset) % (uint)endpoints.Length);
                if ((excluded & (1UL << index)) != 0)
                    continue;
                if (selected < 0 || endpoints[index].ActiveCallCount < endpoints[selected].ActiveCallCount)
                    selected = index;
            }
            return selected;
        }

        private static bool HasSameMembership(
            TEndpoint[] left,
            TEndpoint[] right)
        {
            if (left.Length != right.Length)
                return false;
            for (var index = 0; index < left.Length; index++)
                if (!ReferenceEquals(left[index], right[index]))
                    return false;
            return true;
        }
    }

    internal readonly record struct ClusterReadinessSnapshot(
        int ActiveEndpoints,
        int ReadyEndpoints,
        int ReadyConnections,
        int ReadyEndpointDelta,
        bool MembershipChanged);

    internal sealed class EndpointSelectionSnapshot<TEndpoint>(
        TEndpoint[] endpoints,
        SharpLinkEndpointCandidate[] candidates)
    {
        public static readonly EndpointSelectionSnapshot<TEndpoint> Empty = new([], []);
        public TEndpoint[] Endpoints { get; } = endpoints;
        public SharpLinkEndpointCandidate[] Candidates { get; } = candidates;
    }
}
