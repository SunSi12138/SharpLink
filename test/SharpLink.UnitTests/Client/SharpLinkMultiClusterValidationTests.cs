using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging.Abstractions;
using SharpLink.Client;

namespace SharpLink.UnitTests.Client;

public sealed class SharpLinkMultiClusterValidationTests : SharpLinkMultiClusterClientTestBase
{
    [Test]
    public async Task CoordinatorSettingsShouldBeRejectedDuringValidationAndAfterBuildOrDisposal()
    {
        using var builder = CreateDynamicBuilder()
            .AddCluster("dynamic", child => child.UseTransport(new TestClientTransportFactory()),
                slot => slot.AllowDynamicContracts = true);
        var discovery = new CountingManifestSource(() =>
        {
            RequireSettingsRejected(builder);
            return [];
        });
        builder.UseGeneratedDiscoverySources(discovery, FixedGeneratedClusterRouteSource.Empty);

        await using var client = builder.Build();
        Ensure(discovery.CreateSnapshotCount == 1, "the build must exercise the validation phase");
        RequireSettingsRejected(builder);

        var abandoned = CreateDynamicBuilder();
        abandoned.Dispose();
        RequireSettingsRejected(abandoned);
    }

    [Test]
    public async Task OverlappingConfigurationsShouldKeepTheFirstPublishedLimits()
    {
        using var builder = CreateDynamicBuilder()
            .AddCluster("dynamic", child => child.UseTransport(new TestClientTransportFactory()),
                slot => slot.AllowDynamicContracts = true)
            .Configure(options => options.MaxClusters = 0);

        // Validation belongs to Build. A second callback can correct the draft while the first is pending.
        SharpLinkMultiClusterOptions? retained = null;
        RequireRejected(() => builder.Configure(stale =>
        {
            stale.MaxClusters = 3;
            var update = LongRunningTestWorker.Run(() => builder.Configure(options =>
            {
                options.MaxClusters = 1;
                retained = options;
            }));
            update.WaitAsync(RaceCoordinationTimeout).GetAwaiter().GetResult();
        }));

        Ensure(retained is not null, "the competing callback must finish before the stale update is rejected");
        retained!.MaxClusters = 0;
        builder.Configure(options => Ensure(options.MaxClusters == 1,
            "a stale update or retained callback argument must not change the published limit"));
        await using var client = builder.Build();
    }

    private static void RequireSettingsRejected(SharpLinkMultiClusterClientBuilder builder)
    {
        var invoked = false;
        RequireRejected(() => builder.Configure(_ => invoked = true));
        Ensure(!invoked, "a rejected configuration must not run the application callback");
        RequireRejected(() => builder.UseRequestTimeout());
        RequireRejected(() => builder.UseRequestTimeout(TimeSpan.FromSeconds(2)));
        RequireRejected(() => builder.DisableRequestTimeout());
        RequireRejected(() => builder.UseLoggerFactory(NullLoggerFactory.Instance));
        RequireRejected(() => builder.UseLoggerFactoryIfUnset(NullLoggerFactory.Instance));
        RequireRejected(() => builder.UseGeneratedDiscoverySources(
            FixedGeneratedManifestSource.Empty, FixedGeneratedClusterRouteSource.Empty));
    }

    private static void RequireRejected(Action action, [CallerArgumentExpression(nameof(action))] string? expression = null)
    {
        try { action(); }
        catch (InvalidOperationException) { return; }
        throw new Exception($"Expected the coordinator builder to reject {expression}.");
    }

    [Test]
    public Task EmptySlotShouldRequireExplicitDynamicOptIn()
    {
        var builder = CreateDynamicBuilder()
            .AddCluster("dynamic", child => child.UseTransport(new TestClientTransportFactory()));

        return EnsureThrows<InvalidOperationException>(() =>
        {
            _ = builder.Build();
            return Task.CompletedTask;
        });
    }

    [Test]
    public async Task UnknownContractShouldFailWithoutSelectingAnotherCluster()
    {
        var transport = new TestClientTransportFactory();
        await using var client = CreateStaticBuilder()
            .AddCluster("orders", child => child.UseTransport(transport))
            .Build();

        await EnsureThrows<InvalidOperationException>(() =>
        {
            _ = client.CreateProxy<IUnroutedContract>();
            return Task.CompletedTask;
        });
        Ensure(transport.ConnectCount == 0, "an unrouted contract must not dial the configured child");
    }

    [Test]
    public async Task BuildShouldRejectZeroClustersAndConnectionBudgetOverflow()
    {
        await EnsureThrows<InvalidOperationException>(() =>
        {
            _ = CreateDynamicBuilder().Build();
            return Task.CompletedTask;
        });

        await EnsureThrows<InvalidOperationException>(() =>
        {
            _ = CreateStaticBuilder()
                .Configure(options => options.MaxTotalConfiguredConnections = 1)
                .AddCluster("orders", child => child.UseTransport(new TestClientTransportFactory()))
                .AddCluster("plugins", child => child.UseTransport(new TestClientTransportFactory()),
                    slot => slot.AllowDynamicContracts = true)
                .Build();
            return Task.CompletedTask;
        });
    }

    [Test]
    public async Task SingleEndpointSlotsShouldUseTheirFixedConnectionBudget()
    {
        await using var client = CreateStaticBuilder()
            .Configure(options => options.MaxTotalConfiguredConnections = 2)
            .AddCluster("orders", child => child.UseEndpoints(
                [Endpoint("orders", 5001)],
                static _ => new TestClientTransportFactory()))
            .AddCluster("plugins", child => child.UseEndpoints(
                [Endpoint("plugins", 5002)],
                static _ => new TestClientTransportFactory()),
                slot => slot.AllowDynamicContracts = true)
            .Build();

        Ensure(RequireStatus(client, "orders").RuntimeState == SharpLinkClusterState.Inactive,
            "single-endpoint slots fit their configured fixed-client budget");
    }

    [Test]
    public async Task SingleEndpointCollectionsShouldUseTheirFixedConnectionBudget()
    {
        await using var client = CreateStaticBuilder()
            .Configure(options => options.MaxTotalConfiguredConnections = 2)
            .AddCluster("orders", child => child.UseEndpoints(
                new OneShotEndpointEnumerable(Endpoint("orders", 5001)),
                static _ => new TestClientTransportFactory()))
            .AddCluster("plugins", child => child.UseEndpoints(
                new OneShotEndpointEnumerable(Endpoint("plugins", 5002)),
                static _ => new TestClientTransportFactory()),
                slot => slot.AllowDynamicContracts = true)
            .Build();

        Ensure(RequireStatus(client, "orders").RuntimeState == SharpLinkClusterState.Inactive,
            "one-endpoint collections must use their fixed-client budget without a second enumeration");
    }

    [Test]
    public async Task StaticEndpointClustersShouldUseTheirEffectiveConnectionBudget()
    {
        await using var client = CreateStaticBuilder()
            .Configure(options => options.MaxTotalConfiguredConnections = 2)
            .AddCluster("orders", child => child
                .UseEndpoints(
                    [Endpoint("orders-a", 5001), Endpoint("orders-b", 5002)],
                    static _ => new TestClientTransportFactory())
                .UseCluster(static options =>
                {
                    options.MaxConnections = 4;
                    options.MaxConnectionsPerEndpoint = 1;
                }))
            .Build();

        Ensure(RequireStatus(client, "orders").RuntimeState == SharpLinkClusterState.Inactive,
            "a static cluster must count its endpoint-capped connection capacity during coordinator preflight");
    }
}
