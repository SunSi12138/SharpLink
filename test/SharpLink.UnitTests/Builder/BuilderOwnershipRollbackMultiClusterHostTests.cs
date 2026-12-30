using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SharpLink.Client;
using SharpLink.Hosting;

namespace SharpLink.UnitTests.Builder;

public partial class BuilderOwnershipRollbackTests
{
    [Test]
    public void UnpublishedMultiClusterRegistrationShouldReleaseAcceptedChildren()
    {
        var services = new ServiceCollection();
        var transport = new AsyncRollbackTransport();
        var resolver = new TrackingResolver("host resolver cleanup failed");
        var original = new InvalidOperationException("host configuration failed");

        var failure = Capture(() => services.AddSharpLinkMultiClusterClient(builder =>
        {
            builder.AddCluster("first", c => c.UseTransport(transport), s => s.AllowDynamicContracts = true)
                .AddCluster("second", c => c.UseEndpointResolver(resolver, static _ => new NoopClientTransport()),
                    s => s.AllowDynamicContracts = true);
            throw original;
        }));

        Ensure(failure is AggregateException aggregate && ReferenceEquals(aggregate.InnerExceptions[0], original)
            && Contains(failure, "host resolver cleanup failed"), "host registration must retain both failures");
        Ensure(transport.DisposeCount == 1 && resolver.DisposeCount == 1,
            "the unpublished registration must release every child");
    }

    [Test]
    public async Task RepeatedMultiClusterRegistrationFailureShouldLeaveExistingBuilderUsable()
    {
        var services = new ServiceCollection();
        var transport = new TrackingClientTransport(null, null);
        var registered = services.AddSharpLinkMultiClusterClient(builder =>
            builder.UseGeneratedDiscoverySources(FixedGeneratedManifestSource.Empty, FixedGeneratedClusterRouteSource.Empty)
                .AddCluster("existing", c => c.UseTransport(transport), s => s.AllowDynamicContracts = true));
        var original = new InvalidOperationException("repeated configuration failed");

        var failure = Capture(() => services.AddSharpLinkMultiClusterClient(_ => throw original));
        Ensure(ReferenceEquals(failure, original) && transport.DisposeCount == 0,
            "a failed repeated registration must not consume the registered builder");
        var retry = services.AddSharpLinkMultiClusterClient(builder => builder.DisableRequestTimeout());
        Ensure(ReferenceEquals(registered, retry), "retry must configure the published builder");
        var client = retry.Build();
        await client.DisposeAsync();
        Ensure(transport.DisposeCount == 1, "the completed coordinator releases the transport");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task MultiClusterHostShutdownBeforeStartShouldReleaseChildrenOnce(bool stopFirst)
    {
        var transport = new AsyncRollbackTransport();
        var builder = CreateMultiClusterBuilder()
            .AddCluster("unused", c => c.UseTransport(transport), s => s.AllowDynamicContracts = true);
        var host = CreateMultiClusterHost(builder);

        if (stopFirst)
            await host.StopAsync(default);
        else
            await host.DisposeAsync();
        Ensure(transport.DisposeCount == 1, "shutdown must await the unbuilt transport");
        await host.StopAsync(default);
        await host.DisposeAsync();
        Ensure(transport.DisposeCount == 1, "subsequent shutdowns must join the first cleanup");
    }

    [Test]
    public async Task MultiClusterHostFailedPreflightShouldReleaseChildren()
    {
        var transport = new AsyncRollbackTransport();
        var builder = SharpLinkMultiClusterClientBuilder.Create()
            .AddCluster("unused", c => c.UseTransport(transport), s => s.AllowDynamicContracts = true);
        var host = CreateMultiClusterHost(builder);

        try
        {
            await host.StartAsync(default);
            throw new Exception("the missing request-timeout policy should prevent startup");
        }
        catch (InvalidOperationException failure) when (Contains(failure, "request-timeout policy"))
        {
        }
        await host.DisposeAsync();
        Ensure(transport.DisposeCount == 1, "failed host startup must release the abandoned child once");
    }

    [Test]
    public async Task MultiClusterHostRollbackShouldAllowReentrantStop()
    {
        SharpLinkMultiClusterClientHostedService? host = null;
        var transport = new StopOnRollbackTransport(() => host!.StopAsync(default));
        var builder = CreateMultiClusterBuilder()
            .AddCluster("invalid", static _ => { }, s => s.AllowDynamicContracts = true)
            .AddCluster("unused", c => c.UseTransport(transport), s => s.AllowDynamicContracts = true);
        host = CreateMultiClusterHost(builder);

        try
        {
            await host.StartAsync(default);
            throw new Exception("the missing child topology should prevent startup");
        }
        catch (InvalidOperationException failure) when (Contains(failure, "Transport, endpoint(s), or an endpoint resolver"))
        {
        }
        await (transport.Shutdown ?? throw new Exception("cleanup must be able to initiate shutdown"));
        Ensure(transport.DisposeCount == 1, "rollback remains the sole owner during concurrent host shutdown");
    }

    private static SharpLinkMultiClusterClientHostedService CreateMultiClusterHost(SharpLinkMultiClusterClientBuilder builder)
        => new(builder, new SharpLinkMultiClusterClientAccessor(), NullLoggerFactory.Instance);

    private sealed class StopOnRollbackTransport(Func<Task> stop) : IClientTransportFactory
    {
        public Task? Shutdown { get; private set; }
        public int DisposeCount { get; private set; }

        public ValueTask<ITransportConnection> ConnectAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromException<ITransportConnection>(new NotSupportedException());

        public async ValueTask DisposeAsync()
        {
            DisposeCount++;
            // Bound the synchronous call only. The returned task joins this very cleanup.
            await Task.Run(() => { Shutdown = stop(); }).WaitAsync(TimeSpan.FromSeconds(5));
        }
    }
}
