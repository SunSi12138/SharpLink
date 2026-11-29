using System.Diagnostics;
using System.Reflection;
using SharpLink.Abstractions;
using SharpLink.Client;
using SharpLink.Runtime;
using SharpLink.Sdk;
using SharpLink.Server;

namespace SharpLink.T01OneWayPilot;

[RpcContract]
public interface IOneWayPilot : IService
{
    [Oneway]
    [NonCancellable]
    ValueTask PublishEventAsync(int code, long sequence, string tag);
}

[RpcService]
public sealed class OneWayPilotService : IOneWayPilot
{
    internal const string Tag = "allocation-gate";
    private long _order = -1;
    private readonly OfferLedger? _ledger;
    private readonly bool _positive;

    public OneWayPilotService() { } // Required by the generator; the fixture explicitly registers its own instance.
    internal OneWayPilotService(OfferLedger ledger, bool positive) => (_ledger, _positive) = (ledger, positive);
    private long _completed;
    private long _invalid;

    internal long Completed => Interlocked.Read(ref _completed);
    internal long Invalid => Interlocked.Read(ref _invalid);

    public ValueTask PublishEventAsync(int code, long sequence, string tag)
    {
        var entered = Stopwatch.GetTimestamp();
        var previous = Interlocked.Exchange(ref _order, sequence);
        var valid = sequence > previous && code == 7 && tag == Tag;
        // Positive control only: hold validated delivery at the fixture's business
        // boundary. Primary runs use the same clock reads and checking, without the hold.
        if (valid && _positive && sequence % 25 == 0)
            Thread.Sleep(2);
        var delivered = Stopwatch.GetTimestamp();
        if (!valid || _ledger is null || !_ledger.Delivered(sequence, entered, delivered))
            Interlocked.Increment(ref _invalid);
        Interlocked.Increment(ref _completed);
        return ValueTask.CompletedTask;
    }
}

internal sealed class Fixture : IOfferSink, IAsyncDisposable
{
    private readonly SharpLinkClient _client;
    private readonly SharpLinkServer _server;
    private readonly IOneWayPilot _rpc;
    private readonly OneWayPilotService _service;
    private readonly ClientConnection _clientConnection;
    private readonly ServerConnectionRegistry _registry;
    private readonly ServerConnectionState _serverConnection;

    private Fixture(SharpLinkClient client, SharpLinkServer server, IOneWayPilot rpc, OneWayPilotService service)
    {
        (_client, _server, _rpc, _service) = (client, server, rpc, service);
        var selector = _client.GetVersionConnections().Single();
        if (!selector.TryGetConnection(out var connection))
            throw new InvalidOperationException("No prepared client connection.");
        _clientConnection = connection;
        _registry = typeof(SharpLinkServer).GetField("_connectionRegistry",
            BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(_server) as ServerConnectionRegistry
            ?? throw new InvalidOperationException("No server connection registry.");
        _serverConnection = _registry.SnapshotActive().Single();
        if (selector.ObservedSession is not { } peer ||
            peer.PhysicalSessionId != _serverConnection.NStudyPhysicalIdentity ||
            _serverConnection.Session.Input is not SharedMemoryPipeReader ||
            _clientConnection.Session.Input is not SharedMemoryPipeReader)
            throw new InvalidOperationException("Expected two real, unwrapped SHM readers on one prepared Session.");
    }

    internal Guid PhysicalSession => _serverConnection.NStudyPhysicalIdentity;
    public long Completed => _service.Completed;

    internal static async Task<Fixture> CreateAsync(OfferLedger ledger, bool positive)
    {
        var name = $"t01-ow-pilot-{Guid.NewGuid():N}";
        var service = new OneWayPilotService(ledger, positive);
        var serverBuilder = SharpLinkServerBuilder.Create()
            .UseTransport(new SharedMemoryServerTransportListener(name))
            .UseHeartbeat(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10));
        serverBuilder.ReplaceService<IOneWayPilot>(service);
        var server = (SharpLinkServer)serverBuilder.Build();
        var client = (SharpLinkClient)SharpClientBuilder.Create()
            .UseSharedMemory(name).DisableRequestTimeout()
            .UseHeartbeat(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10)).Build();
        try
        {
            using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await server.StartAsync(startup.Token).ConfigureAwait(false);
            await client.ConnectAsync(startup.Token).ConfigureAwait(false);
            var proxy = client.CreateProxy<IOneWayPilot>(new RpcProxyOptions());
            await proxy.PrepareAsync(TimeSpan.FromSeconds(10), startup.Token).ConfigureAwait(false);
            return new(client, server, proxy.Service, service);
        }
        catch
        {
            try { await client.DisposeAsync().ConfigureAwait(false); }
            finally { await server.DisposeAsync().ConfigureAwait(false); }
            throw;
        }
    }

    public ValueTask SendAsync(int offerId) => _rpc.PublishEventAsync(7, offerId, OneWayPilotService.Tag);

    // A snapshot per offered tick (outside individual sends) records backlog without
    // waiting for the transport, a read arm, delivery, or a prior send-pump state.
    public Backlog Observe(int succeeded, long completedBefore) => new(succeeded, Completed - completedBefore,
        _clientConnection.Session.QueuedSendBytes, _serverConnection.Session.QueuedSendBytes);

    internal async Task<Drain> DrainAsync(long expectedDeliveries)
    {
        var start = Stopwatch.GetTimestamp();
        while (true)
        {
            var state = CaptureDrain(expectedDeliveries);
            if (state.IsDrained || !state.SameConnection || state.Delivered > expectedDeliveries ||
                state.InvalidDeliveries != 0 || Stopwatch.GetElapsedTime(start) >= TimeSpan.FromSeconds(5))
                return state;
            await Task.Delay(2).ConfigureAwait(false);
        }
    }

    private Drain CaptureDrain(long expected)
    {
        var clientSession = _clientConnection.Session;
        var serverSession = _serverConnection.Session;
        var same = _client.ReadyConnectionCount == 1 && _clientConnection.CanAcceptCalls &&
            _registry.TryGetValue(serverSession.Id, out var registered) && ReferenceEquals(registered, _serverConnection) &&
            _serverConnection.LifecycleState == ServerConnectionLifecycleState.Ready && serverSession.CanAcceptCalls;
        return new(expected, Completed, _service.Invalid, same,
            ((ISharpLinkClientDrainInspector)_client).ActiveCallCount,
            _clientConnection.ActiveCallCount, _clientConnection.CallAdmissionReservationCount,
            clientSession.QueuedSendBytes, clientSession.HasPendingSendPumpIdleWait,
            ((SharedMemoryPipeReader)clientSession.Input).HasPendingDataWait,
            _server.ActiveCallCountForDiagnostics, _server.PendingCallAdmissionsForDiagnostics,
            _serverConnection.ActiveCalls, _serverConnection.CallCancellations.Count,
            serverSession.QueuedSendBytes, serverSession.HasPendingSendPumpIdleWait,
            ((SharedMemoryPipeReader)serverSession.Input).HasPendingDataWait);
    }

    public async ValueTask DisposeAsync()
    {
        try { await _client.DisposeAsync().ConfigureAwait(false); }
        finally { await _server.DisposeAsync().ConfigureAwait(false); }
    }
}

internal readonly record struct Drain(
    long ExpectedDeliveries, long Delivered, long InvalidDeliveries, bool SameConnection,
    int LogicalClientCalls, int PendingClientCalls, int ClientReservations, long ClientSendBytes,
    bool ClientSendIdle, bool ClientReceivePending, int GlobalServerCalls, int PendingServerAdmissions,
    int ServerConnectionCalls, int ServerCancellations, long ServerSendBytes, bool ServerSendIdle, bool ServerReceivePending)
{
    public bool IsDrained => SameConnection && Delivered == ExpectedDeliveries && InvalidDeliveries == 0 &&
        LogicalClientCalls == 0 && PendingClientCalls == 0 && ClientReservations == 0 &&
        ClientSendBytes == 0 && ClientSendIdle && ClientReceivePending &&
        GlobalServerCalls == 0 && PendingServerAdmissions == 0 && ServerConnectionCalls == 0 && ServerCancellations == 0 &&
        ServerSendBytes == 0 && ServerSendIdle && ServerReceivePending;
}
