using SharpLink.Client;
using static SharpLink.UnitTests.Client.SharpLinkClientLifecycleReconnectSupport;
using static SharpLink.UnitTests.Client.SharpLinkClientLifecycleSharedSupport;

namespace SharpLink.UnitTests.Client;

[NotInParallel]
public sealed class EndpointTopologyEngineTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Test]
    [Arguments("fixed")]
    [Arguments("static")]
    [Arguments("dynamic")]
    public async Task ShrinkDuringSelectionPreservesReservationsAndDrainsTheIdleMember(string topology)
    {
        var factory = new SequenceClientTransportFactory();
        await using var client = Build(topology, factory);
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);
        var first = await factory.WaitForConnectionAsync(0);
        var source = GetSource(topology, client);
        var cohort = await ClientInvokerTestHelper.PrepareCohortAsync(client, first);

        // Trigger expansion through a real balanced invocation, with only the original
        // member bound. The expanded member cannot receive an existing cohort's call.
        Ensure(source.TryBeginUntrackedCall(), "the source accepts work");
        try
        {
            await CompleteUnaryAsync(client, cohort, first);
            await WaitUntilAsync(() => client.ReadyConnectionCount == 2);
        }
        finally
        {
            source.EndUntrackedCall();
        }

        var second = await factory.WaitForConnectionAsync(1);
        var pinned = await ClientInvokerTestHelper.PrepareAsync(client, second);
        Ensure(pinned.TryGetReadyPinnedConnection(out var selected) && !ReferenceEquals(selected, source),
            "the second route is pinned to the expanded member");

        Ensure(source.TryReserveExactCallAdmission(), "the first member holds a selection reservation");
        var shrunk = false;
        Task<int> call;
        long requestId;
        try
        {
            client._callAdmissionReservedTestHook = connection =>
            {
                Ensure(ReferenceEquals(connection, selected), "a pinned call must not use the endpoint picker");
                var runtime = (ISharpLinkClient)client;
                var result = topology == "fixed"
                    ? runtime.UpdateFixedConnectionPoolSizing(1, 1)
                    : runtime.UpdateClusterConnectionPoolSizing(1, 1);
                result.RequirePublished();
                Ensure(client.ReadyConnectionCount == 2 && source.CanAcceptCalls && selected.CanAcceptCalls,
                    "shrink must defer retirement while both selections are transferring into calls");
                // Let the first selection go while the second is still reserved.
                // The next reconciliation therefore has exactly one idle choice.
                source.ReleaseCallAdmissionReservation();
                shrunk = true;
            };
            call = ClientInvokerTestHelper.InvokeUnaryAsync(client, pinned).AsTask();
            var request = await second.WaitForSentPacket(ProtocolV2FrameType.Request).WaitAsync(Timeout);
            requestId = unchecked((long)request.RequestId);
        }
        finally
        {
            client._callAdmissionReservedTestHook = null;
            if (!shrunk)
                source.ReleaseCallAdmissionReservation();
        }

        await WaitUntilAsync(() => client.ReadyConnectionCount == 1 && source.State == ClientConnectionState.Closed);
        await second.InjectInt32ResponseAsync(requestId);
        Ensure(shrunk && await call.WaitAsync(Timeout) == 0, "selection completed on its original session");
        Ensure(selected.CanAcceptCalls && selected.CallAdmissionReservationCount == 0 &&
            source.CallAdmissionReservationCount == 0 && factory.ConnectCount == 2,
            "the surviving member is available and no spare dial or selection leaked");
        await CompleteUnaryAsync(client, pinned, second);
    }

    [Test]
    [Arguments("fixed")]
    [Arguments("static")]
    [Arguments("dynamic")]
    public async Task ReconnectRejectsAnOldPinnedRouteAndAcceptsAFreshBinding(string topology)
    {
        var factory = new SequenceClientTransportFactory();
        await using var client = Build(topology, factory);
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);
        var first = await factory.WaitForConnectionAsync(0);
        var old = GetSource(topology, client);
        var stale = await ClientInvokerTestHelper.PrepareAsync(client, first);
        old.Session.NotifyDisconnected(new IOException("force physical replacement"));
        var second = await factory.WaitForConnectionAsync(1);
        await WaitUntilAsync(() => client.ReadyConnectionCount == 1 && !old.CanAcceptCalls);
        var current = GetSource(topology, client);
        Ensure(!ReferenceEquals(old, current), "recovery must publish a fresh physical owner");
        var fresh = await ClientInvokerTestHelper.PrepareAsync(client, second);

        async Task InvokeStaleAsync() => _ = await ClientInvokerTestHelper.InvokeUnaryAsync(client, stale);
        var failure = await CaptureSharpLinkExceptionAsync(InvokeStaleAsync().WaitAsync(Timeout));
        Ensure(failure.Code == SharpLinkErrorCode.Unavailable && current.CallAdmissionReservationCount == 0,
            "a stale route cannot cross a reconnect even when the replacement offers the same method");
        await CompleteUnaryAsync(client, fresh, second);
    }

    [Test]
    [Arguments("fixed")]
    [Arguments("static")]
    [Arguments("dynamic")]
    public async Task RawPeerRouteCannotUseAnOrdinaryConnection(string topology)
    {
        var factory = new SequenceClientTransportFactory();
        await using var client = Build(topology, factory);
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);
        var source = GetSource(topology, client);
        using var cancellation = new CancellationTokenSource(Timeout);
        var result = await CaptureSharpLinkExceptionAsync(
            client.InvokePeerRouteAsync(RpcRouteId.Pack(1, 1), default, cancellation.Token).AsTask());
        Ensure(result.Code == SharpLinkErrorCode.ConnectionClosed &&
            source.CallAdmissionReservationCount == 0 && source.PendingCalls.Count == 0,
            "peer handles must fail before a normal client connection acquires a reservation");
    }

    private static async Task CompleteUnaryAsync(
        SharpLinkClient client, SharpLinkClient.PreparedBindingSite site, TestTransportConnection transport)
    {
        var call = ClientInvokerTestHelper.InvokeUnaryAsync(client, site).AsTask();
        var request = await transport.WaitForSentPacket(ProtocolV2FrameType.Request).WaitAsync(Timeout);
        await transport.InjectInt32ResponseAsync(unchecked((long)request.RequestId));
        Ensure(await call.WaitAsync(Timeout) == 0, "the exact selected session completed its call");
    }

    private static ClientConnection GetSource(string topology, SharpLinkClient client)
        => topology == "fixed" ? GetOnlyReadyConnection(client) : GetClusterReadyConnection(client, "primary");

    private static SharpLinkClient Build(string topology, SequenceClientTransportFactory factory)
    {
        var endpoint = CreateEndpoint("primary", 7301);
        static void ConfigureCluster(SharpLinkClientBuilder builder)
            => builder.UseCluster(options =>
            {
                options.MinReadyEndpoints = 1;
                options.MaxConnections = 2;
                options.MaxConnectionsPerEndpoint = 2;
                options.MaxRetiringConnections = 1;
            });

        return topology switch
        {
            "fixed" => ClientBuilderTestHelper.Build(factory, builder =>
                builder.UseConnectionPool(options => options.MaxConnections = 2)),
            "static" => ClientBuilderTestHelper.BuildStatic(
                [new StaticEndpointConfiguration(endpoint, factory),
                 new StaticEndpointConfiguration(CreateEndpoint("spare", 7302), new NonConnectingFactory())],
                ConfigureCluster),
            "dynamic" => ClientBuilderTestHelper.BuildDynamic(new DelegateSharpLinkEndpointResolver(
                    _ => ValueTask.FromResult(new SharpLinkEndpointSnapshot(1, [endpoint])),
                    pollingInterval: TimeSpan.FromHours(1)),
                _ => factory, ConfigureCluster),
            _ => throw new ArgumentOutOfRangeException(nameof(topology))
        };
    }
}
