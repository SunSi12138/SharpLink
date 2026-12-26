using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Threading.Channels;
using SharpLink.Abstractions;
using SharpLink.Client;
using SharpLink.Sdk;
using SharpLink.Server;

namespace SharpLink.Benchmarks;

internal static partial class ClusterStudy
{
    private sealed class Resolver(SharpLinkEndpoint[] endpoints) : ISharpLinkEndpointResolver
    {
        private readonly Channel<SharpLinkEndpointSnapshot> _updates = Channel.CreateUnbounded<SharpLinkEndpointSnapshot>();

        public ValueTask<SharpLinkEndpointSnapshot> ResolveAsync(CancellationToken cancellationToken)
            => ValueTask.FromResult(new SharpLinkEndpointSnapshot(1, endpoints));

        public IAsyncEnumerable<SharpLinkEndpointSnapshot> WatchAsync(CancellationToken cancellationToken)
            => _updates.Reader.ReadAllAsync(cancellationToken);

        public ValueTask PublishAsync(bool restore)
            => _updates.Writer.WriteAsync(new SharpLinkEndpointSnapshot(restore ? 3 : 2,
                restore ? endpoints : endpoints[1..]));

        public ValueTask DisposeAsync()
        {
            _updates.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }

    // Connection lifetime gives each physical session a stable reply tag without a
    // second contended counter on every call. A third instance is only legal after re-add.
    private sealed class Node(int index)
    {
        private int _created;
        internal volatile Task? ExpansionGate;
        internal volatile bool Slow;

        internal IRpcAllocationBaseline Create(IServiceProvider provider)
        {
            int ordinal = Interlocked.Increment(ref _created) - 1;
            if (ordinal >= (index == 0 ? Width * 2 : Width))
                throw new InvalidOperationException("Unexpected connection replacement.");
            return new TaggedAdd(this, index * Width + ordinal % Width);
        }
    }

    private sealed class TaggedAdd(Node node, int slot) : IRpcAllocationBaseline
    {
        public ValueTask<int> AddAsync(int left, int right)
        {
            var result = left + right + slot;
            if (node.ExpansionGate is { } gate)
                return CompleteAsync(gate, result);
            return node.Slow ? CompleteAsync(Task.Delay(DelayMs), result + SlowBit) : ValueTask.FromResult(result);
        }

        private static async ValueTask<int> CompleteAsync(Task wait, int result)
        {
            await wait;
            return result;
        }
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly Node[] _nodes = Enumerable.Range(0, NodeCount).Select(i => new Node(i)).ToArray();
        private readonly List<SharpLinkServer> _servers = [];
        private readonly List<ServerConnectionRegistry> _registries = [];
        private Resolver _resolver = null!;
        private ClientConnection[] _peers = [];
        private ServerConnectionState[] _remote = [];
        internal Guid[] Sessions { get; private set; } = [];
        internal SharpLinkClient Client { get; private set; } = null!;
        internal RpcProxy<IRpcAllocationBaseline> Proxy { get; private set; } = null!;

        internal async Task StartAsync()
        {
            using var startup = new CancellationTokenSource(Timeout);
            var endpoints = new SharpLinkEndpoint[NodeCount];
            for (var i = 0; i < NodeCount; i++)
            {
                var builder = SharpLinkServerBuilder.Create()
                    .UseTcp(0, IPAddress.Loopback)
                    .UseHeartbeat(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20))
                    .DisableAutomaticServiceRegistration()
                    .ReplaceService<IRpcAllocationBaseline>(_nodes[i].Create, SharpLinkServiceLifetime.Connection);
                var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
                endpoints[i] = new() { Id = $"node-{i}", Address = new SharpLinkTcpAddress("127.0.0.1", port) };
                var server = (SharpLinkServer)builder.Build();
                _servers.Add(server);
                await server.StartAsync(startup.Token);
                _registries.Add(typeof(SharpLinkServer).GetField(
                    "_connectionRegistry", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(server)
                    as ServerConnectionRegistry ?? throw new InvalidOperationException("Server registry unavailable."));
            }
            _resolver = new Resolver(endpoints);
            Client = (SharpLinkClient)SharpClientBuilder.Create()
                .UseEndpointResolver(_resolver, SharpLinkTransportFactories.Sockets())
                .UseHeartbeat(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20))
                .DisableRequestTimeout()
                .UseCluster(options =>
                {
                    options.MaxEndpoints = options.MinReadyEndpoints = NodeCount;
                    options.MaxConnections = options.MaxRetiringConnections = NodeCount * Width;
                    options.MaxConnectionsPerEndpoint = Width;
                }).Build();
            await Client.ConnectAsync(startup.Token);
            Proxy = Client.CreateProxy<IRpcAllocationBaseline>(new RpcProxyOptions { BalancePreparedEndpoints = true });
            await WaitUntilAsync(() => Client.ReadyConnectionCount == NodeCount, "initial connections");
            await ExpandAsync();
        }

        private async Task ExpandAsync()
        {
            // A second concurrent call on the same busy endpoint triggers normal expansion.
            // Keep the first wave in flight until the transport has been published.
            Apply(Client, Policy.RoundRobin);
            await Proxy.PrepareAsync(Timeout);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            foreach (var node in _nodes)
                node.ExpansionGate = release.Task;
            Task<int[]> wave;
            try
            {
                var first = Enumerable.Range(0, NodeCount).Select(_ => Proxy.Service.AddAsync(0, 0).AsTask()).ToArray();
                await WaitUntilAsync(() => Client.PendingCallCount == NodeCount, "first expansion wave");
                wave = Task.WhenAll(first.Concat(Enumerable.Range(0, NodeCount)
                    .Select(_ => Proxy.Service.AddAsync(0, 0).AsTask())));
                await WaitUntilAsync(() => Client.ReadyConnectionCount == NodeCount * Width, "pool expansion");
            }
            finally
            {
                release.TrySetResult();
                foreach (var node in _nodes)
                    node.ExpansionGate = null;
            }
            var replies = await wave.WaitAsync(Timeout);
            for (var node = 0; node < NodeCount; node++)
                if (replies.Count(slot => slot / Width == node) != Width)
                    throw new InvalidOperationException("Expansion wave did not cover every endpoint.");
            await Proxy.PrepareAsync(Timeout);
        }

        internal async Task EnterAsync(Phase phase)
        {
            _nodes[0].Slow = phase == Phase.Slow;
            if (phase == Phase.Removed)
            {
                await _resolver.PublishAsync(restore: false);
                await WaitUntilAsync(() => Client.ReadyConnectionCount == (NodeCount - 1) * Width &&
                    _registries[0].SnapshotOwned().Length == 0, "removed endpoint cleanup");
            }
            if (phase == Phase.Recovered)
            {
                await _resolver.PublishAsync(restore: true);
                await WaitUntilAsync(() => Client.ReadyConnectionCount == (NodeCount - 1) * Width + 1, "re-add");
                foreach (var policy in Enum.GetValues<Policy>())
                {
                    Apply(Client, policy);
                    for (var i = 0; i < 16; i++)
                    {
                        var slot = await Proxy.Service.AddAsync(0, 0).AsTask().WaitAsync(Timeout);
                        if (slot is < Width or >= NodeCount * Width)
                            throw new InvalidOperationException("Unprepared replacement received traffic.");
                    }
                }
                await ExpandAsync();
            }
            Capture(phase);
            await RequireDrainedAsync();
        }

        private void Capture(Phase phase)
        {
            var previous = Sessions;
            var ready = Client.GetVersionConnections();
            _remote = _registries.SelectMany(r => r.SnapshotActive()).ToArray();
            _peers = ready.Select(s => s.TryGetConnection(out var connection) ? connection :
                throw new InvalidOperationException("Lost client session.")).ToArray();
            Sessions = _remote.Select(s => s.VersionSessionIdentity).Order().ToArray();
            var expected = phase == Phase.Removed ? (NodeCount - 1) * Width : NodeCount * Width;
            if (_peers.Length != expected || Sessions.Length != expected || Sessions.Distinct().Count() != expected ||
                Sessions.Contains(Guid.Empty) || _peers.Any(c => !c.Session.IsPlainTcp) ||
                _remote.Any(r => !r.Session.IsPlainTcp) ||
                !ready.Select(s => s.ObservedSession?.PhysicalSessionId ?? Guid.Empty).Order().SequenceEqual(Sessions) ||
                previous.Intersect(Sessions).Count() != Math.Min(previous.Length, Sessions.Length))
                throw new InvalidOperationException("Unexpected physical sessions across topology change.");
            for (var node = 0; node < NodeCount; node++)
            {
                var owned = _registries[node].SnapshotActive();
                if (owned.Length != (phase == Phase.Removed && node == 0 ? 0 : Width) ||
                    ready.Count(s => s.EndpointId == $"node-{node}" &&
                        owned.Any(r => r.VersionSessionIdentity == s.ObservedSession?.PhysicalSessionId)) != owned.Length)
                    throw new InvalidOperationException("Physical sessions mapped to the wrong endpoint.");
            }
        }

        internal async Task RequireDrainedAsync()
        {
            await WaitUntilAsync(() =>
                ((ISharpLinkClientDrainInspector)Client).ActiveCallCount == 0 &&
                Client.PendingCallCount == 0 && Client.ActiveClientCallCount == 0 &&
                _peers.All(c => c.ActiveCallCount == 0 && c.CallAdmissionReservationCount == 0 &&
                    c.Session.QueuedSendBytes == 0 && c.Session.HasPendingSendPumpIdleWait) &&
                _servers.All(s => s.ActiveCallCountForDiagnostics == 0 && s.PendingCallAdmissionsForDiagnostics == 0) &&
                _remote.All(r => r.ActiveCalls == 0 && r.CallCancellations.Count == 0 &&
                    r.Session.QueuedSendBytes == 0 && r.Session.HasPendingSendPumpIdleWait), "drain");
            if (Client.ReadyConnectionCount != Sessions.Length || _peers.Any(c => !c.CanAcceptCalls) ||
                _remote.Any(r => !r.Session.CanAcceptCalls) ||
                !_registries.SelectMany(r => r.SnapshotActive()).Select(s => s.VersionSessionIdentity)
                    .Order().SequenceEqual(Sessions))
                throw new InvalidOperationException("Connection changed within a phase.");
        }

        private static async Task WaitUntilAsync(Func<bool> condition, string operation)
        {
            var start = Stopwatch.GetTimestamp();
            while (!condition())
            {
                if (Stopwatch.GetElapsedTime(start) >= Timeout)
                    throw new TimeoutException($"Timed out during {operation}.");
                await Task.Delay(5);
            }
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (Client is not null)
                    await Client.DisposeAsync();
            }
            finally
            {
                await Task.WhenAll(_servers.Select(s => s.DisposeAsync().AsTask()));
            }
        }
    }
}
