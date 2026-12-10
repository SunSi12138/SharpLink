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

        Ensure(client.GetClusterRuntimeState("orders") == SharpLinkClusterState.Ready,
            "explicit ConnectAsync establishes connectivity, independently of local startup");
        Ensure(client.GetClusterReadiness("orders") == SharpLinkReadinessState.NotReady,
            "legacy ConnectAsync must not implicitly start the child lifecycle or publish canonical readiness");
        Ensure(client.TryGetClusterStatus("orders", out var status),
            "configured cluster status query should succeed after legacy ConnectAsync");
        Ensure(status.RuntimeState == client.GetClusterRuntimeState("orders"),
            "status should preserve the canonical cluster runtime-state domain");
        Ensure(status.Readiness == client.GetClusterReadiness("orders"),
            "status readiness must match the canonical child readiness getter rather than legacy connection state");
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
    public void ScopedObservationsMustBeImplementedWithoutFallingBackToAggregateConnectivity()
    {
        var contract = typeof(ISharpLinkMultiClusterClient);
        Ensure(contract.GetMethod(nameof(ISharpLinkMultiClusterClient.WaitForReadyAsync),
            [typeof(SharpLinkClusterKey), typeof(CancellationToken)])?.IsAbstract == true,
            "a scoped wait cannot silently start or join every child connection");
        Ensure(contract.GetMethod(nameof(ISharpLinkMultiClusterClient.GetClusterRuntimeState))?.IsAbstract == true &&
               contract.GetMethod(nameof(ISharpLinkMultiClusterClient.GetClusterReadiness))?.IsAbstract == true &&
               contract.GetMethod(nameof(ISharpLinkMultiClusterClient.TryGetClusterStatus))?.IsAbstract == true,
            "third-party coordinators must implement the distinct status domains and presence result");
    }
}
