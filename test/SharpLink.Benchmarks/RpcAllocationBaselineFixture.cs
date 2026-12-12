using System;
using System.Diagnostics;
using System.IO.Pipes;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;
using SharpLink.Abstractions;
using SharpLink.Client;
using SharpLink.Runtime;
using SharpLink.Sdk;
using SharpLink.Server;

namespace SharpLink.Benchmarks;

[RpcContract]
public interface IRpcAllocationBaseline : IService
{
    // Unlike the existing allocation gate's Add, do not select the idempotent invocation path.
    [NonCancellable]
    ValueTask<int> AddAsync(int left, int right);
}

internal sealed class RpcAllocationBaselineFixture : IAsyncDisposable
{
    private readonly SharpLinkClient _client;
    private readonly SharpLinkServer _server;
    private readonly ClientConnection _clientConnection;
    private readonly ServerConnectionState _serverConnection;
    private readonly ServerConnectionRegistry _registry;
    private readonly RpcAllocationBaselineService _service;

    private RpcAllocationBaselineFixture(
        SharpLinkClient client, SharpLinkServer server, IRpcAllocationBaseline rpc,
        RpcAllocationBaselineService service, string transport)
    {
        (_client, _server, Rpc, _service) = (client, server, rpc, service);
        var selector = client.GetVersionConnections().Single();
        if (!selector.TryGetConnection(out var clientConnection))
            throw new InvalidOperationException("The prepared client Session was lost.");
        _clientConnection = clientConnection;

        // Same setup-only access used by ServerCallAdmissionHotPathBenchmarks. No production probe
        // and no snapshot/reflection allocation inside any measurement window.
        _registry = typeof(SharpLinkServer).GetField(
                "_connectionRegistry", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.GetValue(server) as ServerConnectionRegistry
            ?? throw new InvalidOperationException("Cannot resolve the server connection registry.");
        _serverConnection = _registry.SnapshotActive().Single();
        if (selector.ObservedSession is not { } peer || peer.PhysicalSessionId != _serverConnection.VersionSessionIdentity)
            throw new InvalidOperationException("The ready peers do not identify the same prepared physical Session.");
        ClientTransport = Observe(_clientConnection.Session);
        ServerTransport = Observe(_serverConnection.Session);
        if (ClientTransport != transport || ServerTransport != transport)
            throw new InvalidOperationException("Connected RPC transport differs from the allocation profile.");
    }

    // Check the actual transport once after Prepare, not the requested builder setting.
    private static string Observe(RpcSession session)
    {
        if (session.IsPlainTcp)
            return "tcp";
        if (session.LocalEndPoint is UnixDomainSocketEndPoint || session.RemoteEndPoint is UnixDomainSocketEndPoint)
            return "uds";
        const BindingFlags fields = BindingFlags.NonPublic | BindingFlags.Instance;
        var transport = typeof(RpcSession).GetField("_transport", fields)?.GetValue(session);
        if (transport is SharedMemoryTransportConnection)
            return "sharedmemory";
        if (transport is StreamTransportConnection &&
            typeof(StreamTransportConnection).GetField("_stream", fields)?.GetValue(transport)
                is NamedPipeClientStream or NamedPipeServerStream)
            return "namedpipe";
        throw new InvalidOperationException("Unknown allocation transport.");
    }

    internal string ClientTransport { get; }
    internal string ServerTransport { get; }
    internal IRpcAllocationBaseline Rpc { get; }

    internal Guid PhysicalSession => _serverConnection.VersionSessionIdentity;

    internal static async Task<RpcAllocationBaselineFixture> CreateAsync(
        int concurrency, bool suspendHandler, bool timed, string transport = "tcp")
    {
        var service = new RpcAllocationBaselineService(concurrency, suspendHandler);
        var serverBuilder = SharpLinkServerBuilder.Create();
        var clientBuilder = SharpClientBuilder.Create();
        var name = $"sl-alloc-{Guid.NewGuid():N}";
        switch (transport)
        {
            case "tcp":
                serverBuilder.UseTcp(0, IPAddress.Loopback);
                var port = ((IPEndPoint)serverBuilder.Transport!.LocalEndPoint!).Port;
                clientBuilder.UseTcp(IPAddress.Loopback.ToString(), port);
                break;
            case "sharedmemory":
                serverBuilder.UseSharedMemory(name);
                clientBuilder.UseSharedMemory(name);
                break;
            case "namedpipe":
                serverBuilder.UseNamedPipe(name);
                clientBuilder.UseNamedPipe(name);
                break;
            case "uds" when OperatingSystem.IsLinux() || OperatingSystem.IsMacOS():
                // A unique relative path stays short for deep checkouts. The listener owns cleanup.
                serverBuilder.UseUds(name);
                clientBuilder.UseUds(name);
                break;
            default:
                throw new NotSupportedException("Unsupported allocation transport on this platform.");
        }
        serverBuilder.UseHeartbeat(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20));
        clientBuilder.UseHeartbeat(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20));
        serverBuilder.ReplaceService<IRpcAllocationBaseline>(service);
        if (timed)
            clientBuilder.UseRequestTimeout();
        else
            clientBuilder.DisableRequestTimeout();

        var server = (SharpLinkServer)serverBuilder.Build();
        var client = (SharpLinkClient)clientBuilder.Build();
        try
        {
            using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await server.StartAsync(startup.Token).ConfigureAwait(false);
            await client.ConnectAsync(startup.Token).ConfigureAwait(false);
            var rpc = await BenchmarkEnvironment.PrepareServiceAsync<IRpcAllocationBaseline>(
                client, startup.Token).ConfigureAwait(false);
            return new(client, server, rpc, service, transport);
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            await server.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal HandlerCounts CaptureHandlerCounts() => _service.GetCounts();

    internal DrainState CaptureDrainState()
    {
        var sameConnection = _client.ReadyConnectionCount == 1 && _clientConnection.CanAcceptCalls &&
            _registry.TryGetValue(_serverConnection.Session.Id, out var current) &&
            ReferenceEquals(current, _serverConnection) &&
            _serverConnection.LifecycleState == ServerConnectionLifecycleState.Ready &&
            _serverConnection.Session.CanAcceptCalls;
        return new(
            sameConnection,
            ((ISharpLinkClientDrainInspector)_client).ActiveCallCount,
            _clientConnection.ActiveCallCount,
            _clientConnection.CallAdmissionReservationCount,
            _clientConnection.Session.QueuedSendBytes,
            _clientConnection.Session.HasPendingSendPumpIdleWait,
            _server.ActiveCallCountForDiagnostics,
            _server.PendingCallAdmissionsForDiagnostics,
            _serverConnection.ActiveCalls,
            _serverConnection.CallCancellations.Count,
            _serverConnection.Session.QueuedSendBytes,
            _serverConnection.Session.HasPendingSendPumpIdleWait);
    }

    internal DrainState WaitUntilDrained()
    {
        var start = Stopwatch.GetTimestamp();
        var spin = new SpinWait();
        while (true)
        {
            var state = CaptureDrainState();
            if (!state.SameConnection || state.IsDrained || Stopwatch.GetElapsedTime(start) >= TimeSpan.FromSeconds(5))
                return state;
            spin.SpinOnce();
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await _client.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            await _server.DisposeAsync().ConfigureAwait(false);
        }
    }

    internal readonly record struct DrainState(
        bool SameConnection, int LogicalCalls, int PendingCalls, int ClientReservations,
        long ClientSendBytes, bool ClientSendIdle, int GlobalServerCalls, int PendingServerAdmissions,
        int ServerConnectionCalls, int ServerCancellations, long ServerSendBytes, bool ServerSendIdle)
    {
        internal bool IsDrained => SameConnection && LogicalCalls == 0 && PendingCalls == 0 &&
            ClientReservations == 0 && ClientSendBytes == 0 && ClientSendIdle &&
            GlobalServerCalls == 0 && PendingServerAdmissions == 0 && ServerConnectionCalls == 0 &&
            ServerCancellations == 0 && ServerSendBytes == 0 && ServerSendIdle;
    }
}

internal readonly record struct HandlerCounts(int Calls, int Registered, int Published, int Consumed)
{
    internal HandlerCounts Since(HandlerCounts earlier) =>
        new(Calls - earlier.Calls, Registered - earlier.Registered,
            Published - earlier.Published, Consumed - earlier.Consumed);
}

[RpcService]
public sealed class RpcAllocationBaselineService : IRpcAllocationBaseline
{
    private readonly HandlerSlot[] _slots;
    private readonly bool _suspend;

    // The measured server always registers an explicit instance. The generator also needs a
    // default factory for automatic registration; in that case use the synchronous variant.
    public RpcAllocationBaselineService() : this(1, suspend: false) { }

    internal RpcAllocationBaselineService(int concurrency, bool suspend)
    {
        _suspend = suspend;
        _slots = new HandlerSlot[concurrency];
        for (var i = 0; i < concurrency; i++)
            _slots[i] = new HandlerSlot();
    }

    public ValueTask<int> AddAsync(int left, int right)
        => _slots[left].Invoke(left + right, _suspend);

    internal HandlerCounts GetCounts()
    {
        int calls = 0, registered = 0, published = 0, consumed = 0;
        foreach (var slot in _slots)
        {
            var count = slot.GetCounts();
            calls += count.Calls;
            registered += count.Registered;
            published += count.Published;
            consumed += count.Consumed;
        }
        return new(calls, registered, published, consumed);
    }

    private sealed class HandlerSlot : IValueTaskSource<int>, IThreadPoolWorkItem
    {
        private readonly Lock _gate = new();
        private ManualResetValueTaskSourceCore<int> _core = new() { RunContinuationsAsynchronously = true };
        private bool _leased;
        private int _value;
        private int _calls;
        private int _registered;
        private int _published;
        private int _consumed;

        internal ValueTask<int> Invoke(int value, bool suspend)
        {
            Interlocked.Increment(ref _calls);
            if (!suspend)
                return new(value);

            lock (_gate)
            {
                if (_leased)
                    throw new InvalidOperationException("A previous handler call still owns its slot.");
                _leased = true;
                _value = value;
                _core.Reset();
                return new(this, _core.Version);
            }
        }

        internal HandlerCounts GetCounts()
        {
            lock (_gate)
                return new(Volatile.Read(ref _calls), _registered, _published, _consumed);
        }

        public ValueTaskSourceStatus GetStatus(short token)
        {
            lock (_gate)
                return _core.GetStatus(token);
        }

        public void OnCompleted(Action<object?> continuation, object? state, short token,
            ValueTaskSourceOnCompletedFlags flags)
        {
            lock (_gate)
            {
                _core.OnCompleted(continuation, state, token, flags);
                _registered++;
                // Completion cannot start before the core registers a real asynchronous await.
                ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
            }
        }

        public void Execute()
        {
            lock (_gate)
            {
                _core.SetResult(_value);
                _published++;
            }
        }

        public int GetResult(short token)
        {
            lock (_gate)
            {
                var result = _core.GetResult(token);
                // The shared gate makes producer exit precede relinquishing the consumer lease.
                _consumed++;
                _leased = false;
                return result;
            }
        }
    }
}
