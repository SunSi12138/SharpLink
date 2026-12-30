using SharpLink.Client;

namespace SharpLink.UnitTests.Builder;

public partial class BuilderOwnershipRollbackTests
{
    [Test]
    public async Task MultiClusterRejectedConfigurationShouldReleaseOnlyItsOwnTransport()
    {
        var original = new InvalidOperationException("configuration rejected");
        var retained = new TrackingClientTransport(null, null);
        var rejected = new AsyncRollbackTransport();
        var builder = CreateMultiClusterBuilder()
            .AddCluster("retained", c => c.UseTransport(retained), s => s.AllowDynamicContracts = true);

        var failure = Capture(() => builder.AddCluster("retry", child =>
        {
            child.UseTransport(rejected);
            throw original;
        }, s => s.AllowDynamicContracts = true));

        Ensure(ReferenceEquals(original, failure), "successful cleanup must preserve the original exception");
        Ensure(rejected.DisposeCount == 1, "AddCluster must finish asynchronous disposal before returning");
        Ensure(retained.DisposeCount == 0, "the accepted slot must remain available for a later build");
        var client = builder.AddCluster("retry", c => c.UseTransport(new NoopClientTransport()),
            s => s.AllowDynamicContracts = true).Build();
        await client.DisposeAsync();
        Ensure(retained.DisposeCount == 1 && rejected.DisposeCount == 1, "each transport has a single owner");
    }

    [Test]
    public void MultiClusterRejectedConfigurationShouldRetainResolverCleanupFailure()
    {
        var original = new InvalidOperationException("configuration rejected");
        var resolver = new TrackingResolver("rejected resolver cleanup failed");
        var failure = Capture(() => CreateMultiClusterBuilder().AddCluster("invalid", child =>
        {
            child.UseEndpointResolver(resolver, static _ => new NoopClientTransport());
            throw original;
        }, s => s.AllowDynamicContracts = true));

        Ensure(failure is AggregateException aggregate && ReferenceEquals(aggregate.InnerExceptions[0], original),
            "configuration failure must remain primary");
        Ensure(Contains(failure, "rejected resolver cleanup failed") && resolver.DisposeCount == 1,
            "cleanup failure must be reported exactly once");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public void MultiClusterCompileFailureShouldReleaseUncompiledTail(bool includePrefix)
    {
        var prefix = new TrackingClientTransport(null, null);
        var skipped = new TrackingClientTransport(null, null);
        var resolver = new TrackingResolver("tail cleanup failed");
        var builder = CreateMultiClusterBuilder();
        if (includePrefix)
            builder.AddCluster("prefix", c => c.UseTransport(prefix), s => s.AllowDynamicContracts = true);
        builder.AddCluster("invalid", static _ => { }, s => s.AllowDynamicContracts = true)
            .AddCluster("skipped", c => c.UseTransport(skipped), s => s.AllowDynamicContracts = true)
            .AddCluster("resolver", c => c.UseEndpointResolver(resolver, static _ => new NoopClientTransport()),
                s => s.AllowDynamicContracts = true);

        var failure = Capture(() => builder.Build());
        Ensure(failure is AggregateException aggregate &&
            Contains(aggregate.InnerExceptions[0], "Transport, endpoint(s), or an endpoint resolver"),
            "the invalid child topology must remain the primary failure");
        Ensure(Contains(failure, "tail cleanup failed"), "the uncompiled resolver failure must be reported");
        Ensure(Capture(() => builder.Build()) is InvalidOperationException, "compilation consumed the builder");
        Ensure(prefix.DisposeCount == (includePrefix ? 1 : 0) && skipped.DisposeCount == 1 && resolver.DisposeCount == 1,
            "all accepted children must be cleaned up once even if the last cleanup fails");
    }

    [Test]
    public async Task MultiClusterPreflightFailureShouldAllowRetry()
    {
        var transport = new TrackingClientTransport(null, null);
        var builder = SharpLinkMultiClusterClientBuilder.Create()
            .UseGeneratedDiscoverySources(FixedGeneratedManifestSource.Empty, FixedGeneratedClusterRouteSource.Empty)
            .AddCluster("retry", c => c.UseTransport(transport), s => s.AllowDynamicContracts = true);

        var failure = Capture(() => builder.Build());
        Ensure(Contains(failure, "request-timeout policy") && transport.DisposeCount == 0,
            "preflight failure should keep the child available for retry");
        var client = builder.DisableRequestTimeout().Build();
        await client.DisposeAsync();
        Ensure(transport.DisposeCount == 1, "only the completed coordinator should dispose the child");
    }

    [Test]
    public void MultiClusterMaterializationFailureShouldReleaseEachStageOnce()
    {
        var started = new TrackingClientTransport(null, null);
        var failing = new TrackingClientTransport("child materialization failed", null);
        var pending = new TrackingClientTransport(null, "pending child cleanup failed");
        var builder = CreateMultiClusterBuilder()
            .AddCluster("started", c => c.UseTransport(started), s => s.AllowDynamicContracts = true)
            .AddCluster("failing", c => c.UseTransport(failing), s => s.AllowDynamicContracts = true)
            .AddCluster("pending", c => c.UseTransport(pending), s => s.AllowDynamicContracts = true);

        var failure = Capture(() => builder.Build());
        Ensure(Contains(failure, "child materialization failed") && Contains(failure, "pending child cleanup failed"),
            "failure must include both the child error and the pending cleanup error");
        Ensure(started.DisposeCount == 1 && failing.DisposeCount == 1 && pending.DisposeCount == 1,
            "the completed client, failing child and pending plan each have one cleanup owner");
    }

    private sealed class AsyncRollbackTransport : IClientTransportFactory
    {
        public int DisposeCount { get; private set; }

        public ValueTask<ITransportConnection> ConnectAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromException<ITransportConnection>(new NotSupportedException());

        public async ValueTask DisposeAsync()
        {
            await Task.Yield();
            DisposeCount++;
        }
    }
}
