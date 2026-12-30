using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using SharpLink.Client;
using SharpLink.Hosting;
using SharpLink.Server;

namespace SharpLink.UnitTests.Hosting;

public sealed class HostedEndpointOwnershipTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(5);

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task UnstartedEndpointAllowsTransportToJoinItsDisposal(bool server)
    {
        await using var provider = new ServiceCollection().BuildServiceProvider();
        var transport = new ReenteringTransport();
        var host = CreateHost(server, transport, provider);
        var disposal = ((IAsyncDisposable)host).DisposeAsync().AsTask();
        await disposal.WaitAsync(Guard);
        Ensure(ReferenceEquals(disposal, transport.Shutdown), "The callback did not join the original disposal.");
        await VerifyShutdown(host, transport);
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task FailedBuildAllowsTransportToStopHostWithoutLosingFailures(bool server, bool cleanupFails)
    {
        await using var provider = new ServiceCollection().BuildServiceProvider();
        var transport = new ReenteringTransport
        {
            Failure = cleanupFails ? new IOException("rollback failed") : null
        };
        var host = CreateHost(server, transport, provider, invalid: true);
        var failure = await CaptureFailure(host.StartAsync(default));
        if (cleanupFails)
        {
            var aggregate = failure as AggregateException ?? throw new Exception("The rollback failure was lost.");
            Ensure(aggregate.InnerExceptions.Count == 2 &&
                ReferenceEquals(aggregate.InnerExceptions[1], transport.Failure), "Unexpected rollback failure.");
            failure = aggregate.InnerExceptions[0];
        }
        Ensure(failure is InvalidOperationException &&
            failure.Message.Contains(server ? "RequireAuthentication" : "request-timeout policy", StringComparison.Ordinal),
            "The transport callback replaced the original configuration failure.");
        await VerifyShutdown(host, transport);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task StopDuringBuildWaitsForOwnershipWithoutStartingTheEndpoint(bool server)
    {
        await using var provider = new ServiceCollection().BuildServiceProvider();
        var source = new HeldSnapshot();
        var transport = new ReenteringTransport();
        var host = CreateHost(server, transport, provider, source: source);
        var startup = Task.Run(() => host.StartAsync(default));
        Task? stop = null;
        try
        {
            await source.Entered.Task.WaitAsync(Guard);
            var duplicate = await CaptureFailure(Task.Run(() => host.StartAsync(default)));
            Ensure(duplicate is InvalidOperationException &&
                duplicate.Message.Contains("already started", StringComparison.Ordinal),
                "A second start must not claim or abort a pending build.");
            await Task.Run(() => { stop = host.StopAsync(default); }).WaitAsync(Guard);
            Ensure(stop is { IsCompleted: false } && transport.Disposals == 0,
                "Stop must wait for ownership transfer before cleaning up.");
            Ensure(ReferenceEquals(stop, ((IAsyncDisposable)host).DisposeAsync().AsTask()),
                "Concurrent disposal did not join the stop owner.");
        }
        finally { source.Release.TrySetResult(); }

        var failure = await CaptureFailure(startup);
        Ensure(failure is InvalidOperationException && failure.Message.Contains("stopped", StringComparison.Ordinal),
            "The retired host must reject startup after a successful build.");
        await stop!.WaitAsync(Guard);
        await VerifyShutdown(host, transport);
    }

    private static IHostedService CreateHost(bool server, ReenteringTransport transport, IServiceProvider provider,
        bool invalid = false, IGeneratedManifestSource? source = null)
    {
        IHostedService host;
        if (server)
        {
            var builder = SharpLinkServerBuilder.Create().UseTransport(transport)
                .UseGeneratedManifestSource(source ?? FixedGeneratedManifestSource.Empty);
            if (invalid)
                builder.RequireAuthentication();
            host = new SharpLinkServerHostedService(builder, NullLoggerFactory.Instance, provider,
                new SharpLinkServerReadiness(), new Lifetime(), new AnonymousPipeAllocatorAccessor(builder));
        }
        else
        {
            var builder = SharpLinkClientBuilder.Create().UseTransport(transport)
                .UseGeneratedManifestSource(source ?? FixedGeneratedManifestSource.Empty);
            if (!invalid)
                builder.DisableRequestTimeout();
            host = new SharpLinkClientHostedService(builder, new SharpLinkClientAccessor(), NullLoggerFactory.Instance);
        }
        transport.Stop = () => host.StopAsync(default);
        return host;
    }

    private static async Task VerifyShutdown(IHostedService host, ReenteringTransport transport)
    {
        var shared = host.StopAsync(default);
        Ensure(ReferenceEquals(shared, transport.Shutdown), "Reentrant Stop did not receive the shared task.");
        await shared.WaitAsync(Guard);
        await ((IAsyncDisposable)host).DisposeAsync().AsTask().WaitAsync(Guard);
        Ensure(transport.Disposals == 1 && transport.Starts == 0, "Expected one disposal and no transport activity.");
    }

    private static async Task<Exception> CaptureFailure(Task operation)
    {
        try { await operation.WaitAsync(Guard); }
        catch (Exception error) { return error; }
        throw new Exception("The host unexpectedly published the endpoint.");
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private sealed class HeldSnapshot : IGeneratedManifestSource
    {
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IReadOnlyList<ISharpLinkGeneratedAssemblyManifest> CreateSnapshot()
        {
            Entered.TrySetResult();
            Release.Task.WaitAsync(Guard).GetAwaiter().GetResult();
            return [];
        }
    }

    private sealed class ReenteringTransport : IClientTransportFactory, IServerTransportListener
    {
        internal Func<Task> Stop = null!;
        internal Task? Shutdown;
        internal int Disposals;
        internal int Starts;
        internal IOException? Failure;
        public System.Net.EndPoint? LocalEndPoint => null;

        public ValueTask<ITransportConnection> AcceptAsync(CancellationToken cancellationToken = default)
            => ConnectAsync(cancellationToken);

        public ValueTask<ITransportConnection> ConnectAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Starts);
            return ValueTask.FromException<ITransportConnection>(new NotSupportedException());
        }

        public async ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref Disposals);
            // Bound only obtaining the shared task. Joining it here would wait on this cleanup itself.
            await Task.Run(() => { Shutdown = Stop(); }).WaitAsync(Guard);
            if (Failure is { } error)
                throw error;
        }
    }

    private sealed class Lifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => default;
        public CancellationToken ApplicationStopping => default;
        public CancellationToken ApplicationStopped => default;
        public void StopApplication() => throw new Exception("Unexpected endpoint termination.");
    }
}
