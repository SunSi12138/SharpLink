using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SharpLink.Hosting;

namespace SharpLink.IntegrationTests;

public sealed partial class SharedRuntimeHostingTests
{
    [Test]
    [NotInParallel]
    public async Task FailedFirstServerRegistrationReleasesThePreboundPortImmediately()
    {
        var services = NewHostServices();
        services.AddSharpLink();
        SharpLinkServerBuilder? rejected = null;
        IPEndPoint? endpoint = null;
        try
        {
            services.AddSharpLinkServer(server =>
            {
                rejected = server.UseTcp(0, IPAddress.Loopback);
                endpoint = (IPEndPoint)server.Transport!.LocalEndPoint!;
                server.UseRuntime(static _ => { });
            });
            throw new Exception("Shared and private runtime configuration must conflict.");
        }
        catch (InvalidOperationException error) when (error.Message.Contains("AddSharpLink", StringComparison.Ordinal)) { }

        Require(rejected is not null && rejected.Transport is null && endpoint is not null &&
                !services.Any(item => item.ServiceType == typeof(SharpLinkServerBuilder)),
            "The failed registration must release its listener without publishing a builder.");
        // No provider has been built or disposed. Retry on the exact same endpoint.
        var retry = services.AddSharpLinkServer(server => server.UseTcp(endpoint!.Port, endpoint.Address));
        await using var provider = services.BuildServiceProvider();
        _ = provider.GetServices<IHostedService>().ToArray();
        await provider.DisposeAsync();
        Require(retry.Transport is null, "The successful retry must transfer ownership to the host.");
    }

    [Test]
    public async Task FailedFirstClientRegistrationDisposesOnlyTheRejectedFactory()
    {
        var services = NewHostServices();
        services.AddSharpLink();
        var rejected = new TrackingFactory();
        try
        {
            services.AddSharpLinkClient(client => client.UseTransport(rejected).UseRuntime(static _ => { }));
            throw new Exception("Shared and private runtime configuration must conflict.");
        }
        catch (InvalidOperationException error) when (error.Message.Contains("AddSharpLink", StringComparison.Ordinal)) { }

        Require(rejected.Disposals == 1 && !services.Any(item => item.ServiceType == typeof(SharpLinkClientBuilder)),
            "The rejected factory must be disposed before registration returns.");
        var retained = new TrackingFactory();
        var existing = services.AddSharpLinkClient(client => client.UseTransport(retained));
        var failure = new LaterStartupFailure();
        try
        {
            services.AddSharpLinkClient(_ => throw failure);
            throw new Exception("The callback failure was lost.");
        }
        catch (LaterStartupFailure error) when (ReferenceEquals(error, failure)) { }

        Require(retained.Disposals == 0 && ReferenceEquals(existing,
                services.AddSharpLinkClient(client => client.UseRequestTimeout())),
            "Failing a later callback must leave the registered builder usable.");
        await using var provider = services.BuildServiceProvider();
        _ = provider.GetServices<IHostedService>().ToArray();
        await provider.DisposeAsync();
        Require(rejected.Disposals == 1 && retained.Disposals == 1,
            "Only the successful registration should be disposed by the host.");
    }

    [Test]
    public void FailedRegistrationPreservesBothConfigurationAndCleanupErrors()
    {
        var services = NewHostServices();
        var failure = new LaterStartupFailure();
        var cleanup = new IOException("factory disposal failed");
        var factory = new TrackingFactory { CleanupFailure = cleanup };
        try
        {
            services.AddSharpLinkClient(client =>
            {
                client.UseTransport(factory);
                throw failure;
            });
            throw new Exception("The callback failure was lost.");
        }
        catch (AggregateException error)
        {
            Require(factory.Disposals == 1 && error.InnerExceptions.Count == 2 &&
                    ReferenceEquals(error.InnerExceptions[0], failure) && ReferenceEquals(error.InnerExceptions[1], cleanup),
                "Cleanup must preserve the original configuration error and the disposal failure in order.");
        }
    }

    [Test]
    [NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task LaterHostStartupFailureReleasesServerAndClientWithoutStop(bool diOwned)
    {
        using var application = diOwned ? null : new SharpLinkRuntimeContextBuilder().Build();
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        var services = builder.Services;
        if (diOwned)
            services.AddSharpLink();
        var listener = services.AddSharpLinkServer(server =>
        {
            if (application is not null)
                server.UseRuntimeContext(application);
            server.UseTcp(0, IPAddress.Loopback).ReplaceService<IShutdownCleanupProbe>(new ShutdownCleanupProbe());
        });
        var port = ((IPEndPoint)listener.Transport!.LocalEndPoint!).Port;
        services.AddSharpLinkClient(client =>
        {
            if (application is not null)
                client.UseRuntimeContext(application);
            client.UseTcp(IPAddress.Loopback.ToString(), port).UseRequestTimeout();
        });
        services.AddHostedService<FailAfterRpc>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var host = builder.Build();
        await using var owner = (IAsyncDisposable)host;
        var runtime = application ?? host.Services.GetRequiredService<SharpLinkRuntimeContext>();
        var readiness = host.Services.GetRequiredService<ISharpLinkServerReadiness>();
        var accessor = host.Services.GetRequiredService<ISharpLinkClientAccessor>();
        try
        {
            await host.StartAsync(timeout.Token);
            throw new Exception("A later hosted service must abort startup.");
        }
        catch (LaterStartupFailure) { }

        var started = await accessor.GetClientAsync(timeout.Token);
        Require(ReferenceEquals(((SharpLinkClient)started).RuntimeContext, runtime),
            "The hosted client must bind the selected context.");
        // Generic Host can skip StopAsync when a later service failed to start.
        await owner.DisposeAsync();
        Require(readiness.Status == SharpLinkHealthStatus.Unhealthy &&
                started.LifecycleState == SharpLinkClientLifecycleState.Stopped,
            "Disposing the failed host must terminate both transferred endpoints.");
        if (application is not null)
        {
            application.Buffers.Return(application.Buffers.Rent());
            application.Dispose();
        }
        AssertRuntimeReleased(runtime);
    }

    [Test]
    [NotInParallel]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task UnstartedEndpointsReleaseTheirPreboundListenerAndFactory(bool clientFirst, bool invalidRuntime)
    {
        var services = NewHostServices();
        var outbound = new TrackingFactory();
        void AddClient() => services.AddSharpLinkClient(client => client.UseTransport(outbound).UseRequestTimeout());
        if (clientFirst)
            AddClient();
        var builder = services.AddSharpLinkServer(server => server.UseTcp(0, IPAddress.Loopback));
        var endpoint = (IPEndPoint)builder.Transport!.LocalEndPoint!;
        if (!clientFirst)
            AddClient();
        services.AddSharpLink(runtime =>
        {
            if (invalidRuntime)
                runtime.Configure(options => options.Protocol.MaxMetadataBytes = 0);
        });
        await using var provider = services.BuildServiceProvider();
        if (invalidRuntime)
        {
            try
            {
                _ = provider.GetServices<IHostedService>().ToArray();
                throw new Exception("Invalid runtime configuration must fail before serving.");
            }
            catch (ArgumentOutOfRangeException error) when (error.ParamName == "MaxMetadataBytes") { }
        }
        else
        {
            _ = provider.GetServices<IHostedService>().ToArray();
            await provider.DisposeAsync();
        }
        Require(outbound.Disposals == 1 && builder.Transport is null,
            "Untransferred endpoint resources must be reclaimed before a failed resolution returns.");
        await using var rebound = new SocketServerTransportListener(endpoint);
        await provider.DisposeAsync();
        Require(outbound.Disposals == 1, "A second disposal must not reclaim a transport twice.");
    }

    [Test]
    [NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DisposeAndStopJoinTheSameHostedListenerShutdown(bool disposeFirst)
    {
        using var runtime = new SharpLinkRuntimeContextBuilder().Build();
        var services = NewHostServices();
        var listener = new DelayedListener();
        services.AddSharpLinkServer(server => server.UseRuntimeContext(runtime).UseTransport(listener));
        await using var provider = services.BuildServiceProvider();
        var hosted = provider.GetServices<IHostedService>().Single(s => s.GetType().Name == "SharpLinkServerHostedService");
        var cleanup = (IAsyncDisposable)hosted;
        await hosted.StartAsync(CancellationToken.None);
        runtime.Dispose();
        var first = disposeFirst ? cleanup.DisposeAsync().AsTask() : hosted.StopAsync(CancellationToken.None);
        try
        {
            await listener.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var second = disposeFirst ? hosted.StopAsync(CancellationToken.None) : cleanup.DisposeAsync().AsTask();
            Require(ReferenceEquals(first, second) && !first.IsCompleted, "Concurrent shutdown must join the original task.");
            runtime.Buffers.Return(runtime.Buffers.Rent());
        }
        finally
        {
            listener.Release.TrySetResult();
        }
        await first.WaitAsync(TimeSpan.FromSeconds(5));
        await cleanup.DisposeAsync();
        await provider.DisposeAsync();
        Require(listener.Disposals == 1, "The listener must be disposed exactly once.");
        AssertRuntimeReleased(runtime);
    }

    private static ServiceCollection NewHostServices()
    {
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSingleton<IHostApplicationLifetime>(new HostLifetime());
        return services;
    }

    private static void AssertRuntimeReleased(SharpLinkRuntimeContext runtime)
    {
        try
        {
            _ = runtime.Codecs.GetCodec<int>();
            throw new Exception("The last endpoint reference was not released.");
        }
        catch (ObjectDisposedException) { }
    }

    private sealed class LaterStartupFailure : Exception;

    private sealed class FailAfterRpc(ISharpLinkClientAccessor accessor) : IHostedService
    {
        public async Task StartAsync(CancellationToken cancellationToken)
        {
            var client = await accessor.GetClientAsync(cancellationToken);
            await client.WaitForReadyAsync(cancellationToken);
            Require(await client.GetProxy<IShutdownCleanupProbe>().TouchAsync(3, cancellationToken) == 103,
                "The later service must fail only after a successful hosted TCP call.");
            throw new LaterStartupFailure();
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class TrackingFactory : IClientTransportFactory
    {
        internal int Disposals;
        internal Exception? CleanupFailure;
        public ValueTask<ITransportConnection> ConnectAsync(CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref Disposals);
            return CleanupFailure is { } failure ? ValueTask.FromException(failure) : ValueTask.CompletedTask;
        }
    }

    private sealed class DelayedListener : IServerTransportListener
    {
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Disposals;
        public EndPoint? LocalEndPoint => null;

        public async ValueTask<ITransportConnection> AcceptAsync(CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("Unreachable.");
        }

        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref Disposals);
            Entered.TrySetResult();
            return new(Release.Task);
        }
    }
}
