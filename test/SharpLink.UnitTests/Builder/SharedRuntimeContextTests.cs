using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using SharpLink.Client;
using SharpLink.Hosting;
using SharpLink.Server;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.UnitTests.Builder;

public sealed class SharedRuntimeContextTests
{
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task OwnerClosurePreservesBothEndpointsUntilFinalCleanup(bool clientFirst)
    {
        var source = new CountingManifestSource();
        var time = new ManualTimeProvider();
        using var runtime = new SharpLinkRuntimeContextBuilder().UseGeneratedManifestSource(source)
            .UseTimeProvider(time)
            .ConfigureBufferPool(static options => options.InitialCapacity = 2048)
            .ConfigureStateStores(static options => options.StripeCount = 8)
            .Configure(static options => options.Protocol.MaxMetadataBytes = 4096)
            .Build();
        await using var client = (SharpLinkClient)SharpLinkClientBuilder.Create()
            .UseTransport(new Transport()).UseRequestTimeout().UseRuntimeContext(runtime).Build();
        await using var server = (SharpLinkServer)SharpLinkServerBuilder.Create()
            .UseRuntimeContext(runtime).UseTransport(new Transport()).Build();
        var clientQueue = client.ConfigureVersionObserverCore(static (_, _) => ValueTask.CompletedTask);
        var serverQueue = server.ConfigureVersionObserverCore(static (_, _) => ValueTask.CompletedTask);
        var listenerRuntime = Read<SharpLinkRuntimeContext>(server, "_runtimeContext");
        Require(source.Calls == 1 && ReferenceEquals(client.RuntimeContext, runtime) &&
                ReferenceEquals(listenerRuntime, runtime), "Both builders must use the exact frozen context.");
        Require(ReferenceEquals(client.RuntimeContext.Buffers, listenerRuntime.Buffers) &&
                ReferenceEquals(client.RuntimeContext.Codecs, listenerRuntime.Codecs) &&
                ReferenceEquals(time, listenerRuntime.TimeProvider) &&
                runtime.Buffers.InitialCapacity == 2048 && runtime.Concurrency.StripeCount == 8 &&
                runtime.Options.Protocol.MaxMetadataBytes == 4096, "Shared resources and limits must be preserved.");
        Require(!ReferenceEquals(Read<EndpointVersionServices>(server, "_versions").VersionApprovals,
                Read<EndpointVersionServices>(client, "_versions").VersionApprovals),
            "Manual approval capacity belongs to each endpoint.");

        var lateTransport = new Transport();
        var late = SharpLinkClientBuilder.Create().UseTransport(lateTransport).UseRequestTimeout().UseRuntimeContext(runtime);
        runtime.Dispose();
        runtime.Dispose();
        Throws<ObjectDisposedException>(() => late.Build());
        Require(lateTransport.Disposals == 1, "A closed owner must still roll back the configured transport.");
        Throws<ObjectDisposedException>(() => SharpLinkServerBuilder.Create().UseRuntimeContext(runtime));
        IAsyncDisposable first = clientFirst ? client : server;
        IAsyncDisposable last = clientFirst ? server : client;
        await first.DisposeAsync();
        await first.DisposeAsync();
        Require(clientQueue.Snapshot().Sealed == clientFirst && serverQueue.Snapshot().Sealed != clientFirst,
            "Stopping one endpoint must seal only its own observer.");
        runtime.Buffers.Return(runtime.Buffers.Rent());
        _ = runtime.Codecs.GetCodec<int>();
        await last.DisposeAsync();
        await Task.WhenAll(clientQueue.Completion, serverQueue.Completion).WaitAsync(TimeSpan.FromSeconds(5));
        Throws<ObjectDisposedException>(() => runtime.Buffers.Rent());
        Throws<ObjectDisposedException>(() => runtime.Codecs.GetCodec<int>());
    }

    [Test]
    public async Task MaterializationRollbackReturnsOnlyTheFailingBuildersReference()
    {
        using var runtime = new SharpLinkRuntimeContextBuilder().Build(includeGeneratedAssemblyCatalog: false);
        var listener = new Transport(failBinding: true);
        var outbound = new Transport(failBinding: true);
        Throws<BindingFailure>(() => SharpLinkClientBuilder.Create().UseRuntimeContext(runtime)
            .UseTransport(outbound).DisableRequestTimeout().Build());
        Throws<BindingFailure>(() => SharpLinkServerBuilder.Create().UseTransport(listener)
            .UseRuntimeContext(runtime).Build());
        Require(outbound.Disposals == 1 && listener.Disposals == 1, "Each build rolls back its own transport.");
        await using (var client = SharpLinkClientBuilder.Create().UseRuntimeContext(runtime)
            .UseTransport(new Transport()).DisableRequestTimeout().Build())
        {
            _ = runtime.Codecs.GetCodec<int>();
        }
        runtime.Buffers.Return(runtime.Buffers.Rent());
        runtime.Dispose();
        Throws<ObjectDisposedException>(() => runtime.Buffers.Rent());
    }

    [Test]
    public void SharedAndPrivateConfigurationCannotSilentlyOverrideOneAnother()
    {
        using var runtime = new SharpLinkRuntimeContextBuilder().Build(includeGeneratedAssemblyCatalog: false);
        var client = SharpLinkClientBuilder.Create().UseRuntimeContext(runtime);
        var server = SharpLinkServerBuilder.Create().UseRuntimeContext(runtime);
        Throws<ArgumentNullException>(() => SharpLinkClientBuilder.Create().UseRuntimeContext(null!));
        Throws<ArgumentNullException>(() => SharpLinkServerBuilder.Create().UseRuntimeContext(null!));
        Throws<InvalidOperationException>(() => client.UseRuntimeContext(runtime));
        Throws<InvalidOperationException>(() => server.UseRuntimeContext(runtime));
        Throws<InvalidOperationException>(() => client.UseTimeProvider(TimeProvider.System));
        Throws<InvalidOperationException>(() => server.UseProtocol(_ => throw new Exception("callback ran")));
        Throws<InvalidOperationException>(() => client.UseStateStoreConcurrency(_ => { }));
        Throws<InvalidOperationException>(() => server.UseBufferWriterPool(_ => { }));
        Throws<InvalidOperationException>(() => SharpLinkClientBuilder.Create().UseRuntime(_ => { }).UseRuntimeContext(runtime));
        Throws<InvalidOperationException>(() => SharpLinkServerBuilder.Create().UseGeneratedManifestSource(
            FixedGeneratedManifestSource.Empty).UseRuntimeContext(runtime));
        var services = new ServiceCollection();
        services.AddSharpLink();
        Throws<InvalidOperationException>(() => services.AddSharpLink());
        Throws<InvalidOperationException>(() => services.AddSharpLinkServer().UseRuntimeContext(runtime));
        Throws<InvalidOperationException>(() => services.AddSharpLinkClient().UseProtocol(_ => { }));
        var conflicting = new ServiceCollection();
        var original = conflicting.AddSharpLinkClient();
        conflicting.AddSharpLinkServer().UseTimeProvider(TimeProvider.System);
        Throws<InvalidOperationException>(() => conflicting.AddSharpLink());
        original.UseRuntimeContext(runtime);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task TransportReentryJoinsPublishedStopAndPreservesSiblingReference(bool clientFirst)
    {
        using var runtime = new SharpLinkRuntimeContextBuilder().Build(includeGeneratedAssemblyCatalog: false);
        var transport = new Transport();
        await using var client = SharpLinkClientBuilder.Create().UseRuntimeContext(runtime)
            .UseTransport(clientFirst ? transport : new Transport()).UseRequestTimeout().Build();
        await using var server = SharpLinkServerBuilder.Create().UseRuntimeContext(runtime)
            .UseTransport(clientFirst ? new Transport() : transport).Build();
        runtime.Dispose();

        Task Stop() => clientFirst ? client.StopAsync().AsTask() : server.StopAsync(TimeSpan.Zero).AsTask();
        Task? reentered = null;
        transport.OnFirstDispose = () => reentered = Stop();
        var original = Stop();
        await original.WaitAsync(TimeSpan.FromSeconds(5));
        Require(transport.Disposals == 1 && ReferenceEquals(original, reentered),
            "Synchronous same-thread reentry must join the original stop and dispose the transport exactly once.");
        runtime.Buffers.Return(runtime.Buffers.Rent());
        _ = runtime.Codecs.GetCodec<int>();
        if (clientFirst)
            await server.DisposeAsync();
        else
            await client.DisposeAsync();
        Throws<ObjectDisposedException>(() => runtime.Buffers.Rent());
    }

    [Test]
    public async Task FailedStartupListenerReentryJoinsFaultedStop()
    {
        using var runtime = new SharpLinkRuntimeContextBuilder().Build(includeGeneratedAssemblyCatalog: false);
        var listener = new Transport();
        var server = SharpLinkServerBuilder.Create().UseRuntimeContext(runtime).UseTransport(listener).Build();
        await using var client = SharpLinkClientBuilder.Create().UseRuntimeContext(runtime)
            .UseTransport(new Transport()).UseRequestTimeout().Build();
        runtime.Dispose();
        Task? reentered = null;
        listener.OnFirstDispose = () => reentered = server.DisposeAsync().AsTask();
        try
        {
            await server.StartAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            throw new Exception("The listener must fail during startup.");
        }
        catch (NotSupportedException) { }
        var joined = server.StopAsync(TimeSpan.Zero).AsTask();
        Require(ReferenceEquals(joined, reentered) && listener.Disposals == 1,
            "Listener reentry must join the fault cleanup without entering normal stop.");
        try
        {
            await joined.WaitAsync(TimeSpan.FromSeconds(5));
            throw new Exception("Faulted stop lost its original startup exception.");
        }
        catch (NotSupportedException) { }
        runtime.Buffers.Return(runtime.Buffers.Rent());
        await client.DisposeAsync();
        Throws<ObjectDisposedException>(() => runtime.Buffers.Rent());
    }

    [Test]
    public async Task ShutdownTimeoutKeepsContextUntilTransportPhysicallyFinishes()
    {
        var clock = new ManualTimeProvider();
        using var runtime = new SharpLinkRuntimeContextBuilder().UseTimeProvider(clock)
            .Build(includeGeneratedAssemblyCatalog: false);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var listener = new Transport(cleanup: release.Task);
        var server = SharpLinkServerBuilder.Create().UseRuntimeContext(runtime).UseTransport(listener).Build();
        runtime.Dispose();
        var stop = server.StopAsync(TimeSpan.Zero).AsTask();
        try
        {
            Require(listener.Disposals == 1 && clock.ActiveTimerCount != 0,
                "The server should wait on the shared clock for physical transport cleanup.");
            clock.Advance(TimeSpan.FromMinutes(1));
            try
            {
                await stop.WaitAsync(TimeSpan.FromSeconds(5));
                throw new Exception("Expected a bounded shutdown timeout.");
            }
            catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.Internal) { }
            runtime.Buffers.Return(runtime.Buffers.Rent());
        }
        finally
        {
            release.TrySetResult();
        }
        var lifecycle = Read<SharpLinkServer.ServerLifecycleCoordinator>(server, "_lifecycle");
        await Read<Task>(lifecycle, "_serviceCleanupObserver").WaitAsync(TimeSpan.FromSeconds(5));
        Throws<ObjectDisposedException>(() => runtime.Buffers.Rent());
    }

    [Test]
    public async Task ConcurrentOwnerClosureAndEndpointCleanupAreIdempotent()
    {
        using var runtime = new SharpLinkRuntimeContextBuilder().Build(includeGeneratedAssemblyCatalog: false);
        var clients = new ISharpLinkClient[16];
        for (var i = 0; i < clients.Length; i++)
            clients[i] = SharpLinkClientBuilder.Create().UseRuntimeContext(runtime)
                .UseTransport(new Transport()).UseRequestTimeout().Build();
        var tasks = new List<Task>();
        foreach (var client in clients)
        {
            tasks.Add(Task.Run(runtime.Dispose));
            tasks.Add(Task.Run(async () => await client.DisposeAsync()));
            tasks.Add(Task.Run(async () => await client.StopAsync()));
        }
        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5));
        Throws<ObjectDisposedException>(() => runtime.Codecs.GetCodec<int>());
    }

    private static T Read<T>(object target, string name) where T : class
        => (T)target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target)!;

    private static void Require(bool result, string reason)
    {
        if (!result)
            throw new Exception(reason);
    }

    private static void Throws<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new Exception($"Expected {typeof(T).Name}.");
    }

    private sealed class CountingManifestSource : IGeneratedManifestSource
    {
        internal int Calls;
        public IReadOnlyList<ISharpLinkGeneratedAssemblyManifest> CreateSnapshot()
        {
            Calls++;
            return [];
        }
    }

    private sealed class BindingFailure : Exception;

    private sealed class Transport(bool failBinding = false, Task? cleanup = null) :
        IServerTransportListener, IClientTransportFactory, IPerformanceProfileAwareTransport
    {
        internal int Disposals;
        internal Action? OnFirstDispose;
        public System.Net.EndPoint? LocalEndPoint => null;
        public void BindPerformanceProfile(SharpLinkPerformanceProfile profile)
        {
            if (failBinding)
                throw new BindingFailure();
        }

        public ValueTask<ITransportConnection> ConnectAsync(CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<ITransportConnection> AcceptAsync(CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Increment(ref Disposals) == 1)
                OnFirstDispose?.Invoke();
            return cleanup is null ? ValueTask.CompletedTask : new ValueTask(cleanup);
        }
    }
}
