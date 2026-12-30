using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using SharpLink.Client;
using static SharpLink.UnitTests.Client.SharpLinkClientLifecycleSharedSupport;

namespace SharpLink.UnitTests.Client;

public sealed class RemoteManifestLifetimeTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(5);

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FixedPoolShrinkReleasesRetiredManifestsWithoutAnotherPublication(bool holdCalls)
    {
        var transport = new SequenceClientTransportFactory();
        var count = holdCalls ? 2 : 4;
        await using var client = ClientBuilderTestHelper.Build(transport, builder =>
            builder.UseConnectionPool(pool => pool.MinConnections = pool.MaxConnections = count));
        await client.ConnectAsync();
        var connections = Field<ClientConnection[]>(client, "_readyConnections");
        Ensure(connections.Length == count && Matches(client, connections.Select(c => c.Session).ToArray()),
            "Each handshake must install its own manifest before the shrink.");
        try
        {
            if (holdCalls)
                foreach (var connection in connections)
                    Ensure(connection.TryReserveExactCallAdmission() && connection.TryBeginUntrackedCall(),
                        "An in-flight call must pin both physical sessions.");
            ((ISharpLinkClient)client).UpdateFixedConnectionPoolSizing(1, 1).RequirePublished();
            await WaitUntilAsync(() => client.ReadyConnectionCount == 1);
            if (holdCalls)
                Ensure(connections.Any(c => c.State == ClientConnectionState.Draining) &&
                    Matches(client, connections.Select(c => c.Session).ToArray()),
                    "A draining session must keep its manifest until physical closure.");
        }
        finally
        {
            foreach (var connection in connections)
                if (connection.ActiveCallCount != 0)
                    connection.EndUntrackedCall();
        }

        var survivor = GetOnlyReadyConnection(client);
        var retired = connections.Where(c => !ReferenceEquals(c, survivor)).ToArray();
        await WaitUntilAsync(() => Matches(client, survivor.Session) &&
            retired.All(c => !c.Session.IsConnected && !HasSubscriber(c)),
            () => "Both manifest owners and the transport callback must release retired sessions.");
        Ensure(transport.ConnectCount == count && survivor.CanAcceptCalls,
            "The survivor stayed connected without receiving any replacement manifest.");

        var snapshot = Snapshot(client);
        foreach (var retiredConnection in retired)
            Publish(client, retiredConnection.Session, new(long.MaxValue, []));
        Ensure(ReferenceEquals(snapshot, Snapshot(client)) && Matches(client, survivor.Session),
            "A late reader must not republish a terminal session or invalidate current preparation.");

        await client.StopAsync().AsTask().WaitAsync(Guard);
        Ensure(Matches(client) && !HasSubscriber(survivor), "Stop must release the last session as well.");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DialFailureAfterInitialManifestRemovesTheUnpublishedSession(bool cleanupFault)
    {
        var published = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var primary = new SharpLinkException(SharpLinkErrorCode.ConnectionClosed, "Ready publication failed");
        var transport = new FailedReadyTransport(cleanupFault);
        await using var client = ClientBuilderTestHelper.Build(transport, builder =>
            builder.UseBeforeReadyPublicationTestHook(token =>
            {
                published.TrySetResult();
                return new ValueTask(release.Task.WaitAsync(token));
            }));
        var connect = client.ConnectAsync().AsTask();
        await published.Task.WaitAsync(Guard);
        var session = Manifests(client).Keys.Single();
        Ensure(session.IsConnected && Matches(client, session) && client.ReadyConnectionCount == 0,
            "The handshake must publish before any connection owns the transport callback.");
        release.SetException(primary);
        Exception? failure = null;
        try { await connect.WaitAsync(Guard); }
        catch (Exception error) { failure = error; }
        Ensure(failure is not null && ContainsException(failure, e => ReferenceEquals(e, primary)) &&
            ContainsException(failure, e => ReferenceEquals(e, transport.Failure)) == cleanupFault,
            "Manifest cleanup must preserve both the primary error and any transport failure.");
        Ensure(!session.IsConnected && Matches(client), "Failed handshakes must release both manifest owners.");
        Publish(client, session, new(1, []));
        Ensure(Matches(client), "Late delivery cannot restore an unpublished session.");
    }

    private static bool Matches(SharpLinkClient client, params RpcSession[] expected)
    {
        lock (Field<Lock>(client, "_remoteContractManifestGate"))
        {
            var manifests = Manifests(client);
            var snapshot = Snapshot(client);
            if (manifests.Count != expected.Length || snapshot.Length != expected.Length)
                return false;
            foreach (var binding in snapshot)
            {
                var type = binding!.GetType();
                var session = (RpcSession)type.GetProperty("Session")!.GetValue(binding)!;
                var manifest = type.GetProperty("Manifest")!.GetValue(binding);
                if (!expected.Contains(session) || !manifests.TryGetValue(session, out var owner) ||
                    !ReferenceEquals(owner, manifest))
                    return false;
            }
            return true;
        }
    }

    private static Array Snapshot(SharpLinkClient client)
        => Field<Array>(client, "_remoteContractManifestSnapshot");

    private static Dictionary<RpcSession, ProtocolV2ContractManifest> Manifests(SharpLinkClient client)
        => Field<Dictionary<RpcSession, ProtocolV2ContractManifest>>(client, "_remoteContractManifests");

    private static bool HasSubscriber(ClientConnection connection)
        => Field<Action<Exception?>?>(connection.Session, "OnDisconnected")?.GetInvocationList()
            .Any(handler => ReferenceEquals(handler.Target, connection)) == true;

    private static T Field<T>(object owner, string name)
        => (T)owner.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(owner)!;

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "PublishRemoteContractManifest")]
    private static extern void Publish(SharpLinkClient client, RpcSession session, ProtocolV2ContractManifest manifest);

    private sealed class FailedReadyTransport(bool cleanupFault) : IClientTransportFactory
    {
        private readonly TestTransportConnection _transport = new();
        internal Exception Failure { get; } = new IOException("transport teardown failed");

        public async ValueTask<ITransportConnection> ConnectAsync(CancellationToken cancellationToken = default)
        {
            await _transport.InjectSuccessfulHandshakeAsync(cancellationToken: cancellationToken);
            return new RpcSessionTestTransport(_transport.Id, _transport.Input, _transport.Output, async () =>
            {
                await _transport.DisposeAsync();
                if (cleanupFault)
                    throw Failure;
            });
        }

        public ValueTask DisposeAsync() => _transport.DisposeAsync();
    }
}
