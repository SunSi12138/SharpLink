using System.Reflection;
using SharpLink.Client;
using static SharpLink.UnitTests.Client.SharpLinkClientLifecycleSharedSupport;

namespace SharpLink.UnitTests.Client;

public sealed class FixedPoolPreparedCohortTests
{
    [Test]
    public async Task ReadyOrderAndLoadShouldSurviveReorderedAndPartialCohorts()
    {
        var transport = new SequenceClientTransportFactory();
        await using var client = ClientBuilderTestHelper.Build(transport, builder =>
            builder.UseConnectionPool(options => options.MinConnections = options.MaxConnections = 2));
        await client.ConnectAsync();
        var prepared = await ClientInvokerTestHelper.PrepareCohortAsync(client,
            await transport.WaitForConnectionAsync(0), await transport.WaitForConnectionAsync(1));
        // Use the published order, independent of transport creation order.
        var ready = (ClientConnection[])typeof(SharpLinkClient)
            .GetField("_readyConnections", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(client)!;
        var first = prepared.Find(ready[0])!;
        var second = prepared.Find(ready[1])!;
        var aligned = new SharpLinkClient.PreparedBindingSite([first, second]);
        var reversed = new SharpLinkClient.PreparedBindingSite([second, first]);
        var partial = new SharpLinkClient.PreparedBindingSite([second]);

        await ExpectSelectionAsync(aligned, ready[0]);
        await ExpectSelectionAsync(reversed, ready[0]);
        await ExpectSelectionAsync(partial, ready[1]);

        Ensure(ready[0].TryReserveExactCallAdmission(), "hold the first call before pending registration");
        try
        {
            await ExpectSelectionAsync(aligned, ready[1]);
            Ensure(ready[1].TryBeginUntrackedCall(), "keep both connections busy");
            try { await ExpectSelectionAsync(reversed, ready[0]); }
            finally { ready[1].EndUntrackedCall(); }
        }
        finally { ready[0].ReleaseCallAdmissionReservation(); }

        await aligned.RequireRoute(ready[0]).Retire();
        await ExpectSelectionAsync(aligned, ready[1]);
        foreach (var connection in ready)
            Ensure(connection.CallAdmissionReservationCount == 0 && connection.ActiveCallCount == 0,
                "all selections must release their reservations and active calls");

        async Task ExpectSelectionAsync(SharpLinkClient.PreparedBindingSite site, ClientConnection expected)
        {
            ClientConnection? selected = null;
            client._callAdmissionReservedTestHook = connection => selected = connection;
            try { await ClientInvokerTestHelper.InvokeOneWayAsync(client, site); }
            finally { client._callAdmissionReservedTestHook = null; }
            Ensure(ReferenceEquals(selected, expected), "the first least-loaded prepared Ready connection must win");
        }
    }

    [Test]
    public async Task IdleReservationShouldRecheckBothAnAdmissionRaceAndAnActiveCall()
    {
        var transport = new SequenceClientTransportFactory();
        await using var client = ClientBuilderTestHelper.Build(transport);
        await client.ConnectAsync();
        var peer = GetOnlyReadyConnection(client);
        var reservations = 0;
        client._callAdmissionReservedTestHook = _ => reservations++;
        try
        {
            Ensure(peer.TryReserveIdleCallAdmission(), "reserve an idle peer");
            try
            {
                Ensure(!peer.TryReserveIdleCallAdmission(), "another caller has reserved this peer");
                Ensure(peer.CallAdmissionReservationCount == 1, "losing a race must not disturb the winner");
            }
            finally { peer.ReleaseCallAdmissionReservation(); }

            Ensure(peer.TryBeginUntrackedCall(), "occupy the peer before the reservation");
            try
            {
                Ensure(!peer.TryReserveIdleCallAdmission(), "recheck a caller that has become active");
                Ensure(peer.CallAdmissionReservationCount == 0, "return the unsuccessful reservation");
            }
            finally { peer.EndUntrackedCall(); }
            Ensure(reservations == 1, "only the winning reservation reached the caller");
        }
        finally { client._callAdmissionReservedTestHook = null; }
    }

    [Test]
    public async Task ReconnectedSessionAtSameIndexShouldRequireItsOwnPreparation()
    {
        var transport = new SequenceClientTransportFactory();
        await using var client = ClientBuilderTestHelper.Build(transport);
        await client.ConnectAsync();
        var original = await transport.WaitForConnectionAsync(0);
        var oldSite = await ClientInvokerTestHelper.PrepareCohortAsync(client, original);
        await original.DisposeAsync();
        var replacement = await transport.WaitForConnectionAsync(1);
        await WaitUntilAsync(() => client.ReadyConnectionCount == 1 && client.ClusterState == SharpLinkClusterState.Ready);
        var reserved = false;
        client._callAdmissionReservedTestHook = _ => reserved = true;
        try
        {
            await ClientInvokerTestHelper.InvokeOneWayAsync(client, oldSite);
            throw new InvalidOperationException("the old cohort admitted a replacement");
        }
        catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.Unavailable) { }
        finally { client._callAdmissionReservedTestHook = null; }
        Ensure(!reserved && GetOnlyReadyConnection(client).Session.PreparedBindingCount == 0,
            "reusing a Ready index must not transfer a binding or trigger implicit preparation");
        var current = await ClientInvokerTestHelper.PrepareCohortAsync(client, replacement);
        await ClientInvokerTestHelper.InvokeOneWayAsync(client, current);
    }
}
