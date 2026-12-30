using System.Reflection;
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
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task HostedEndpointsShareOneContextRegardlessOfRegistrationOrder(bool runtimeFirst, bool clientFirst)
    {
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSingleton<IHostApplicationLifetime>(new HostLifetime());
        using var clock = new HostClock();
        void AddRuntime() => services.AddSharpLink(builder => builder.UseTimeProvider(clock)
            .ConfigureBufferPool(static options => options.InitialCapacity = 2048));

        if (runtimeFirst)
            AddRuntime();
        var earlyClient = clientFirst ? services.AddSharpLinkClient() : null;
        var listener = services.AddSharpLinkServer(builder => builder.UseTcp(0, IPAddress.Loopback)
            .ReplaceService<IShutdownCleanupProbe>(new ShutdownCleanupProbe()));
        var port = ((IPEndPoint)listener.Transport!.LocalEndPoint!).Port;
        var configured = services.AddSharpLinkClient(builder => builder
            .UseTcp(IPAddress.Loopback.ToString(), port).UseRequestTimeout());
        if (earlyClient is not null)
            Require(ReferenceEquals(earlyClient, configured), "The second callback must configure the original builder.");
        if (!runtimeFirst)
            AddRuntime();

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        await using var host = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        // AddHealthChecks may register its own publisher alongside the SharpLink services.
        var hosted = host.GetServices<IHostedService>()
            .Where(static service => service.GetType().Assembly == typeof(ISharpLinkClientAccessor).Assembly)
            .ToArray();
        Require(hosted.Length == 2, $"Expected two SharpLink hosted services, found {hosted.Length}.");
        var serverService = hosted.Single(item => item.GetType().Name == "SharpLinkServerHostedService");
        var clientService = hosted.Single(item => item.GetType().Name == "SharpLinkClientHostedService");
        var runtime = host.GetRequiredService<SharpLinkRuntimeContext>();
        await serverService.StartAsync(ct);
        await clientService.StartAsync(ct);
        var client = await host.GetRequiredService<ISharpLinkClientAccessor>().GetClientAsync(ct);
        await client.WaitForReadyAsync(ct);
        var server = (SharpLinkServer)serverService.GetType()
            .GetField("_server", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(serverService)!;
        Require(ReferenceEquals(((SharpLinkClient)client).RuntimeContext, runtime) &&
                ReferenceEquals(ServerRegistryTestAccessor.ActiveConnections(server).Values.Single().Session.RuntimeContext, runtime) &&
                ReferenceEquals(runtime.TimeProvider, clock) && runtime.Buffers.InitialCapacity == 2048,
            "The host must resolve the same runtime for both endpoints.");
        Require(ServerRegistryTestAccessor.ServiceCount(server) == 1,
            "Only the explicitly replaced service can be bound through this shared listener.");
        Require(await client.GetProxy<IShutdownCleanupProbe>().TouchAsync(7, ct) == 107,
            "A real generated RPC must use the hosted runtime.");

        if (clientFirst)
        {
            await clientService.StopAsync(ct);
            await serverService.StopAsync(ct);
            runtime.Buffers.Return(runtime.Buffers.Rent());
        }
        // Also exercise the startup-failure cleanup path where the host skips StopAsync.
        await host.DisposeAsync();
        Require(!clock.Disposed, "The caller retains ownership of the time source.");
        try
        {
            _ = runtime.Codecs.GetCodec<int>();
            throw new Exception("DI disposal did not release the shared runtime.");
        }
        catch (ObjectDisposedException) { }
    }

    private static void Require(bool result, string message)
    {
        if (!result)
            throw new Exception(message);
    }

    private sealed class HostLifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => default;
        public CancellationToken ApplicationStopping => default;
        public CancellationToken ApplicationStopped => default;
        public void StopApplication() => throw new Exception("Unexpected shutdown of the shared server.");
    }

    private sealed class HostClock : TimeProvider, IDisposable
    {
        internal bool Disposed;
        public void Dispose() => Disposed = true;
    }
}
