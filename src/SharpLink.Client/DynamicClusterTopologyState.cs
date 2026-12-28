namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    /// <summary>
    /// Owns the resolver-published endpoint generations and the immutable snapshot used by the
    /// dynamic-cluster selection hot path. Mutations are serialized by DynamicClusterRuntime's
    /// existing gate; readers only observe arrays published with volatile reads/writes.
    /// </summary>
    private sealed class DynamicClusterTopologyState : EndpointTopologyState<DynamicEndpointState>, System.Collections.IEnumerable
    {
        private readonly Dictionary<string, DynamicEndpointState> _currentById = new(StringComparer.Ordinal);
        private readonly List<DynamicEndpointState> _allStates = [];
        private DynamicEndpointState[] _current = [];
        private long _lastAcceptedVersion = -1;
        private long _nextGeneration;

        public DynamicClusterTopologyState(
            SharpLinkLoadBalancingStrategy strategy,
            ISharpLinkEndpointSelector? selector)
            : this(strategy, selector, null) { }

        public DynamicClusterTopologyState(
            SharpLinkLoadBalancingStrategy strategy,
            ISharpLinkEndpointSelector? selector,
            ILogger? logger)
            : base(strategy, selector, logger) { }

        public DynamicEndpointState[] Current => _current;
        public IReadOnlyList<DynamicEndpointState> States => _allStates;
        public long LastAcceptedVersion => _lastAcceptedVersion;
        public bool HasAcceptedEmptyTopology => _lastAcceptedVersion >= 0 && _current.Length == 0;

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator()
            => _current.GetEnumerator();

        public Dictionary<string, DynamicEndpointState> SnapshotCurrentById()
            => new(_currentById, StringComparer.Ordinal);

        public DynamicEndpointState CreateState(StaticEndpointConfiguration configuration)
            => new(configuration, Interlocked.Increment(ref _nextGeneration));

        public void AddState(DynamicEndpointState state) => _allStates.Add(state);

        public void RemoveState(DynamicEndpointState state) => _allStates.Remove(state);

        public void CommitCurrent(
            Dictionary<string, DynamicEndpointState> nextById,
            DynamicEndpointState[] current,
            long version)
        {
            _currentById.Clear();
            foreach (var pair in nextById)
                _currentById.Add(pair.Key, pair.Value);
            _current = current;
            _lastAcceptedVersion = version;
        }

        public bool IsCurrent(DynamicEndpointState endpoint)
            => _currentById.TryGetValue(endpoint.Configuration.Endpoint.Id, out var current) &&
               ReferenceEquals(current, endpoint);

        public int CountActiveCurrentInitialDials()
        {
            var count = 0;
            for (var index = 0; index < _current.Length; index++)
                count += _current[index].InitialDialReservations;
            return count;
        }

        public HashSet<IClientTransportFactory> GetOwnedFactories()
        {
            var factories = new HashSet<IClientTransportFactory>(ReferenceEqualityComparer.Instance);
            for (var index = 0; index < _allStates.Count; index++)
                factories.Add(_allStates[index].Configuration.TransportFactory);
            return factories;
        }

        public bool HasUniqueFactoryOwnership(IEnumerable<DynamicEndpointState> created)
        {
            var factories = GetOwnedFactories();
            foreach (var state in created)
            {
                if (!factories.Add(state.Configuration.TransportFactory))
                    return false;
            }
            return true;
        }

        public ClusterReadinessSnapshot PublishReadySnapshot(bool force = false)
            => PublishMembership(_current, force);

        public void Clear()
        {
            _allStates.Clear();
            _currentById.Clear();
            _current = [];
            ClearMembership();
        }
    }

    internal sealed class DynamicEndpointState(StaticEndpointConfiguration configuration, long generation)
        : EndpointStateBase(configuration, generation)
    {
        public override long ConnectionGeneration => Generation;
        public override long FailureKey => Generation;
        public int InitialDialReservations { get; set; }
        public bool Retiring { get; set; }
        public bool FactoryReleased { get; set; }
    }
}
