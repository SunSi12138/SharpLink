namespace SharpLink.Client;

/// <summary>Mutable state of a single endpoint generation, serialized by the topology owner.</summary>
internal abstract class EndpointStateBase
{
    private readonly Func<int> _readyConnectionCountProvider;
    private readonly Func<int> _activeCallCountProvider;
    private ClientConnection[] _readyConnections = [];

    protected EndpointStateBase(StaticEndpointConfiguration configuration, long generation)
    {
        Configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        Generation = generation;
        _readyConnectionCountProvider = GetReadyConnectionCount;
        _activeCallCountProvider = GetActiveCallCount;
    }

    public StaticEndpointConfiguration Configuration { get; }
    public long Generation { get; }
    public abstract long ConnectionGeneration { get; }
    public abstract long FailureKey { get; }

    public SharpLinkEndpointCandidate Candidate => new(
        Configuration.Endpoint, ReadyConnectionCountProvider, ActiveCallCountProvider, Generation);

    public ClientConnection[] ReadyConnections => Volatile.Read(ref _readyConnections);
    public Func<int> ReadyConnectionCountProvider => _readyConnectionCountProvider;
    public Func<int> ActiveCallCountProvider => _activeCallCountProvider;
    public int ConnectingCount { get; set; }
    public long ReconnectDelayTicks { get; set; }
    public long ReadyTimestamp { get; private set; }
    public bool HasReadyTimestamp { get; private set; }
    public Task? ReconnectTask { get; set; }
    public Task? ExpansionTask { get; set; }

    public int ActiveCallCount => GetActiveCallCount();

    public void MarkReadyTimestamp(long timestamp)
    {
        if (HasReadyTimestamp)
            return;
        ReadyTimestamp = timestamp;
        HasReadyTimestamp = true;
    }

    public void ClearReadyTimestamp()
    {
        ReadyTimestamp = default;
        HasReadyTimestamp = false;
    }

    private int GetReadyConnectionCount() => ReadyConnections.Length;

    private int GetActiveCallCount() => EndpointSelectionKernel.CountActiveCalls(ReadyConnections);

    public void PublishReadyConnections(ClientConnection[] connections)
    {
        ArgumentNullException.ThrowIfNull(connections);
        Volatile.Write(ref _readyConnections, connections);
    }
}
