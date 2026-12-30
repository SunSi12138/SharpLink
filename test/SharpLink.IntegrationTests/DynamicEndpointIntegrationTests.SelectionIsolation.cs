using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class DynamicEndpointIntegrationTests
{
    [Test]
    [NotInParallel]
    public async Task SharedPinKeepsEachFixedPoolBindRejectionAfterTheFirstPeerRetires()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var replies = new RuntimeAssemblyIntegrationTests.NStudyOutboundProbe(
            static frame => frame.Header.Type == ContractBindingWire.BindAck);
        var listener = new RuntimeAssemblyIntegrationTests.NStudyFenceListener(
            new SocketServerTransportListener(new IPEndPoint(IPAddress.Loopback, 0)), replies, skip: 1);
        var port = ((IPEndPoint)listener.LocalEndPoint!).Port;
        await using var server = SharpLinkServerBuilder.Create().UseTransport(listener)
            .UseProtocol(options => options.MaxMethodRoutesPerConnection = 1).Build();
        await server.StartAsync(ct);
        await using var client = (SharpLinkClient)SharpLinkClientBuilder.Create()
            .DisableImplicitContractBinding().DisableRequestTimeout().UseTcp("127.0.0.1", port)
            .UseConnectionPool(pool =>
            {
                pool.MinConnections = pool.MaxConnections = 2;
                pool.MaxConcurrentInitialConnections = 1;
            }).Build();
        await client.ConnectAsync(ct);
        var peers = client.GetVersionConnections();
        Ensure(peers[0].TryGetConnection(out var a), "first ready connection");
        Ensure(peers[1].TryGetConnection(out var b), "second ready connection");
        Ensure(a.Session.ReadObservedVersionSession() is null && b.Session.ReadObservedVersionSession() is null,
            "no handshake receipts before the cold calls");
        var balanced = client.CreateProxy<IConnectionBehaviorService>(
            new RpcProxyOptions { BalancePreparedEndpoints = true }).Service;
        replies.StartRecording();
        var leader = balanced.GetEndpointIdAsync().AsTask();
        Task<string> pin;
        try
        {
            await replies.FlushEntered.Task.WaitAsync(ct);
            // Even a Full reply records the physical authority before freeing the Bind slot.
            while (a.Session.ReadObservedVersionSession() is null)
                await Task.Delay(1, ct);
            pin = client.GetProxy<IConnectionBehaviorService>().GetEndpointIdAsync().AsTask();
            Ensure(client.ContractPrepareWaitersForDiagnostics == 2 &&
                b.Session.ReadObservedVersionSession() is null && a.MarkDraining(),
                "A returned Full and left selection while B's reply was still pending");
        }
        finally { replies.Release(); }

        var first = await CaptureSharpLinkException(leader.WaitAsync(ct));
        var second = await CaptureSharpLinkException(pin.WaitAsync(ct));
        Ensure(first.Code == SharpLinkErrorCode.ResourceExhausted &&
            first.DetailCode == SharpLinkErrorDetails.ResourceExhausted.PreparedBindingCapacity &&
            second.Code == first.Code && second.DetailCode == first.DetailCode && !ReferenceEquals(first, second),
            "the cohort reports A's Full and the pin reports B's own Full");
        Ensure(a.Session.ContractBindOperationForDiagnostics == 1 && b.Session.ContractBindOperationForDiagnostics == 1 &&
            client.ContractPrepareWaitersForDiagnostics == 0, "neither rejected Bind is repeated");
    }

    [Test]
    [NotInParallel]
    [Arguments(true, "a", true)]
    [Arguments(true, "a", false)]
    [Arguments(true, "b", true)]
    [Arguments(false, "b", true)]
    public async Task SharedBindRejectionOnlyFailsSelectionsThatNeedTheRejectedPeer(
        bool balancedFirst, string selected, bool handshake)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var clock = new ManualTimeProvider();
        await using var a = await TcpServerScope.StartAsync("a", clock);
        var replies = new RuntimeAssemblyIntegrationTests.NStudyOutboundProbe(
            static frame => frame.Header.Type == ContractBindingWire.BindAck);
        var listener = new RuntimeAssemblyIntegrationTests.NStudyFenceListener(
            new SocketServerTransportListener(new IPEndPoint(IPAddress.Loopback, 0)), replies);
        var port = ((IPEndPoint)listener.LocalEndPoint!).Port;
        await using var b = SharpLinkServerBuilder.Create().UseTransport(listener).UseTimeProvider(clock)
            .UseProtocol(options => options.MaxMethodRoutesPerConnection = 1).Build();
        await b.StartAsync(ct);
        var builder = SharpLinkClientBuilder.Create().DisableRequestTimeout().UseTimeProvider(clock)
            .UseEndpoints([Endpoint("a", a.Port, "blue"), Endpoint("b", port, "green")],
                SharpLinkTransportFactories.Sockets())
            .UseEndpointSelector(new IdSelector(selected))
            .UseCluster(options =>
            {
                options.MinReadyEndpoints = 2;
                options.MaxConnections = 2;
                options.MaxConnectionsPerEndpoint = 1;
            });
        if (handshake)
            builder.RegisterContract<IConnectionBehaviorService>();
        else
            builder.DisableImplicitContractBinding();
        await using var client = (SharpLinkClient)builder.Build();
        await client.ConnectAsync(ct);
        await client.WaitForReadinessAsync(2, ct);
        var peers = client.GetVersionConnections();
        var good = peers.Single(p => p.EndpointId == "a");
        var grant = handshake ? CaptureHandshakeGrant(good) : null;
        Ensure(peers.Single(p => p.EndpointId == "b").TryGetConnection(out var full) &&
            full.Session.PreparedBindingCount == 0, "B is ready without a grant");
        var binds = full.Session.ContractBindOperationForDiagnostics;
        var balanced = client.CreateProxy<IConnectionBehaviorService>(
            new RpcProxyOptions { BalancePreparedEndpoints = true }).Service;
        var pinned = client.GetProxy<IConnectionBehaviorService>();
        var leader = balancedFirst ? balanced : pinned;
        var follower = balancedFirst ? pinned : balanced;
        replies.StartRecording();
        var first = leader.GetEndpointIdAsync().AsTask();
        Task<string> same;
        Task<string> other;
        try
        {
            await replies.FlushEntered.Task.WaitAsync(ct);
            same = leader.GetEndpointIdAsync().AsTask();
            other = follower.GetEndpointIdAsync().AsTask();
            Ensure(client.ContractPrepareWaitersForDiagnostics == 3 && !other.IsCompleted,
                "all callers join the held BindAck before publication or rollback");
        }
        finally { replies.Release(); }

        await RequireFullAsync(first);
        await RequireFullAsync(same);
        if (selected == "b")
            await RequireFullAsync(other);
        else
            Ensure(await other.WaitAsync(ct) == "a", "the pin selects A after B rejects the cohort");
        grant?.AssertReused();
        Ensure(client.ContractPrepareWaitersForDiagnostics == 0 &&
            full.Session.ContractBindOperationForDiagnostics == binds + 1, "the rejected Bind is never repeated");

        async Task RequireFullAsync(Task<string> call)
        {
            var error = await CaptureSharpLinkException(call.WaitAsync(ct));
            Ensure(error.Code == SharpLinkErrorCode.ResourceExhausted &&
                error.DetailCode == SharpLinkErrorDetails.ResourceExhausted.PreparedBindingCapacity,
                "every selection requiring B gets its capacity error");
        }
    }
}
