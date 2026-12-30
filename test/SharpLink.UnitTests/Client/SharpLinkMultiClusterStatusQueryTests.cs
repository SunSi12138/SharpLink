using SharpLink.Abstractions;
using SharpLink.Client;

namespace SharpLink.UnitTests.Client;

public sealed class SharpLinkMultiClusterStatusQueryTests : SharpLinkMultiClusterClientTestBase
{
    [Test]
    public async Task TryGetClusterStatusShouldReturnConfiguredSlotSnapshot()
    {
        await using var client = CreateStaticBuilder()
            .AddCluster("orders", child => child.UseTransport(new TestClientTransportFactory()))
            .Build();

        Ensure(client.TryGetClusterStatus("orders", out var status),
            "configured cluster status query should succeed");
        Ensure(status.Cluster == new SharpLinkClusterKey("orders"),
            "status snapshot should preserve the queried cluster key");
        Ensure(status.RuntimeState == SharpLinkClusterState.Inactive,
            "new child should expose its canonical inactive runtime state");
        Ensure(status.Readiness == SharpLinkReadinessState.NotReady,
            "new child should expose its canonical not-ready state");
    }

    [Test]
    public async Task LegacyConnectStatusShouldPreserveCanonicalChildReadiness()
    {
        await using var client = CreateStaticBuilder()
            .AddCluster("orders", child => child.UseTransport(new TestClientTransportFactory()))
            .Build();

        await client.ConnectAsync();

        Ensure(client.TryGetClusterStatus("orders", out var status),
            "configured cluster status query should succeed after legacy ConnectAsync");
        Ensure(status.RuntimeState == SharpLinkClusterState.Ready,
            "explicit ConnectAsync establishes connectivity independently of local startup");
        Ensure(status.Readiness == SharpLinkReadinessState.NotReady,
            "legacy ConnectAsync must not implicitly start the child lifecycle");
        var child = GetChildClient(client, "orders");
        Ensure(status.RuntimeState == child.ClusterState && status.Readiness == child.Readiness,
            "status matches both canonical state domains of the selected child");
        await client.StopAsync();
        Ensure(!client.TryGetClusterStatus("orders", out var stopped) && stopped == default,
            "shutdown releases all configured slots");
        Ensure(status.RuntimeState == SharpLinkClusterState.Ready && status.Readiness == SharpLinkReadinessState.NotReady,
            "the value captured before shutdown remains unchanged");
    }

    [Test]
    public async Task TryGetClusterStatusShouldReturnFalseForUnknownValidCluster()
    {
        await using var client = CreateStaticBuilder()
            .AddCluster("orders", child => child.UseTransport(new TestClientTransportFactory()))
            .Build();

        var found = client.TryGetClusterStatus("search", out var status);

        Ensure(!found, "a valid but absent cluster should be an expected query miss");
        Ensure(status == default, "an absent cluster should return the default status snapshot");
    }

    [Test]
    public async Task TryGetClusterStatusShouldRejectDefaultClusterKey()
    {
        await using var client = CreateStaticBuilder()
            .AddCluster("orders", child => child.UseTransport(new TestClientTransportFactory()))
            .Build();

        await EnsureThrows<ArgumentException>(() =>
        {
            _ = client.TryGetClusterStatus(default, out _);
            return Task.CompletedTask;
        });
    }

    [Test]
    public async Task CancellingOneScopedWaitMustNotCancelTheChildOrWaitForOtherClusters()
    {
        var orders = new ControlledMutationTransportFactory(blockConnect: true);
        var other = new ControlledMutationTransportFactory(blockConnect: true);
        await using var client = CreateStaticBuilder()
            .AddCluster("orders", child => child.UseTransport(orders))
            .AddCluster("other", child => child.UseTransport(other), slot => slot.AllowDynamicContracts = true)
            .Build();
        await client.StartAsync();
        await Task.WhenAll(orders.ConnectStarted.Task, other.ConnectStarted.Task).WaitAsync(RaceCoordinationTimeout);

        using var caller = new CancellationTokenSource();
        var cancelled = client.WaitForReadyAsync("orders", caller.Token).AsTask();
        var survivor = client.WaitForReadyAsync("orders").AsTask();
        Ensure(!cancelled.IsCompleted && !survivor.IsCompleted, "both callers must actually wait");
        caller.Cancel();
        var failure = await CaptureExceptionAsync(cancelled.WaitAsync(RaceCoordinationTimeout));
        Ensure(failure is OperationCanceledException cancelledBy && cancelledBy.CancellationToken == caller.Token,
            "only the first caller's token should cancel its wait");
        Ensure(!survivor.IsCompleted, "the second caller must remain attached to the selected child");
        orders.ReleaseConnect();
        await survivor.WaitAsync(RaceCoordinationTimeout);

        Ensure(RequireStatus(client, "orders").Readiness == SharpLinkReadinessState.Ready &&
               RequireStatus(client, "other").Readiness == SharpLinkReadinessState.NotReady &&
               client.Readiness == SharpLinkReadinessState.Degraded,
            "the scoped wait must not wait for another child or claim the aggregate is ready");
        await client.StopAsync();
        await client.WaitForShutdownAsync().WaitAsync(RaceCoordinationTimeout);
        Ensure(orders.DisposeCount == 1 && other.DisposeCount == 1, "stop must return both transports exactly once");
    }
}
