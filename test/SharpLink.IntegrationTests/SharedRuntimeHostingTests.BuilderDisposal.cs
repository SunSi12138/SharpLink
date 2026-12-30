using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using SharpLink.Hosting;

namespace SharpLink.IntegrationTests;

public sealed partial class SharedRuntimeHostingTests
{
    [Test]
    [NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public void AbandonedHostRegistrationsReleaseTheirResourcesWithoutResolvingHostedServices(bool failBuild)
    {
        var application = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        var direct = new TrackingFactory();
        var child = new TrackingFactory();
        using var server = application.Services.AddSharpLinkServer(b => b.UseTcp(0, IPAddress.Loopback));
        var endpoint = (IPEndPoint)server.Transport!.LocalEndPoint!;
        using var client = application.Services.AddSharpLinkClient(b => b.UseTransport(direct).UseRequestTimeout());
        using var coordinator = application.Services.AddSharpLinkMultiClusterClient(b => b.UseRequestTimeout()
            .AddCluster("worker", c => c.UseTransport(child), s => s.AllowDynamicContracts = true));
        if (failBuild)
        {
            application.ConfigureContainer(new DefaultServiceProviderFactory(), static _ => throw new LaterStartupFailure());
            try
            {
                using var unexpected = application.Build();
                throw new Exception("Container configuration must reject host construction.");
            }
            catch (LaterStartupFailure) { }
        }
        else
        {
            using var unstarted = application.Build();
        }

        server.Dispose();
        client.Dispose();
        coordinator.Dispose();
        using var rebound = SharpLinkServerBuilder.Create().UseTcp(endpoint.Port, endpoint.Address);
        server.Dispose();
        client.Dispose();
        coordinator.Dispose();
        Require(server.Transport is null && direct.Disposals == 1 && child.Disposals == 1,
            "Each abandoned registration must release its resources exactly once.");
        RequireConsumed(() => server.Build());
        RequireConsumed(() => client.Build());
        RequireConsumed(() => coordinator.Build());
    }

    [Test]
    public async Task DisposingBuildersDuringDiscoveryAndAfterBuildLeavesOwnershipWithTheRuntime()
    {
        var direct = new TrackingFactory();
        var child = new TrackingFactory();
        var listener = new DelayedListener();
        listener.Release.SetResult();
        using var server = SharpLinkServerBuilder.Create().UseTransport(listener);
        using var client = SharpLinkClientBuilder.Create().UseTransport(direct).UseRequestTimeout();
        using var coordinator = SharpLinkMultiClusterClientBuilder.Create().UseRequestTimeout()
            .AddCluster("worker", c => c.UseTransport(child), s => s.AllowDynamicContracts = true);
        var serverDiscovery = new DisposeDuringDiscovery(server);
        var clientDiscovery = new DisposeDuringDiscovery(client);
        var clusterDiscovery = new DisposeDuringDiscovery(coordinator);
        server.UseGeneratedManifestSource(serverDiscovery);
        client.UseGeneratedManifestSource(clientDiscovery);
        coordinator.UseGeneratedDiscoverySources(clusterDiscovery, FixedGeneratedClusterRouteSource.Empty);

        await using (var builtServer = server.Build())
        await using (var builtClient = client.Build())
        await using (var builtCoordinator = coordinator.Build())
        {
            Require(serverDiscovery.Called && clientDiscovery.Called && clusterDiscovery.Called,
                "Each build must exercise disposal inside discovery.");
            server.Dispose();
            client.Dispose();
            coordinator.Dispose();
            Require(listener.Disposals == 0 && direct.Disposals == 0 && child.Disposals == 0,
                "Disposing a builder cannot take resources away from the build or runtime.");
        }

        Require(listener.Disposals == 1 && direct.Disposals == 1 && child.Disposals == 1,
            "Only the published runtimes release the resources.");
    }

    [Test]
    public void DisposingCoordinatorAfterFailedValidationReleasesEveryChildDespiteCleanupErrors()
    {
        var failure = new IOException("child disposal failed");
        var retained = new TrackingFactory();
        var failing = new TrackingFactory { CleanupFailure = failure };
        using var builder = SharpLinkMultiClusterClientBuilder.Create()
            .AddCluster("retained", c => c.UseTransport(retained), s => s.AllowDynamicContracts = true)
            .AddCluster("failing", c => c.UseTransport(failing), s => s.AllowDynamicContracts = true);
        try
        {
            _ = builder.Build();
            throw new Exception("Missing timeout policy must reject the build.");
        }
        catch (InvalidOperationException error) when (error.Message.Contains("request-timeout policy", StringComparison.Ordinal)) { }
        Require(retained.Disposals == 0 && failing.Disposals == 0,
            "Recoverable preflight validation must leave the builder mutable.");

        try
        {
            builder.Dispose();
            throw new Exception("Cleanup failure was lost.");
        }
        catch (IOException error) when (ReferenceEquals(error, failure)) { }
        builder.Dispose();
        Require(retained.Disposals == 1 && failing.Disposals == 1,
            "Cleanup must finish all children and must never retry a failed disposal.");
        RequireConsumed(() => builder.Build());
    }

    private sealed class DisposeDuringDiscovery(IDisposable owner) : IGeneratedManifestSource
    {
        internal bool Called { get; private set; }

        public IReadOnlyList<ISharpLinkGeneratedAssemblyManifest> CreateSnapshot()
        {
            Called = true;
            owner.Dispose();
            return [];
        }
    }

    private static void RequireConsumed(Action build)
    {
        try { build(); }
        catch (InvalidOperationException error) when (error.Message.Contains("consumed", StringComparison.Ordinal)) { return; }
        throw new Exception("A disposed builder must reject all subsequent builds.");
    }
}
