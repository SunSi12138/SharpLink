using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using SharpLink.Hosting;

namespace SharpLink.IntegrationTests;

public sealed partial class SharedRuntimeHostingTests
{
    [Test]
    [Arguments(false, false, false)]
    [Arguments(false, true, false)]
    [Arguments(false, false, true)]
    [Arguments(true, false, false)]
    [Arguments(true, true, false)]
    [Arguments(true, false, true)]
    public async Task ClientHostCancellationOnlyEndsOneWait(bool multiCluster, bool disposeFirst, bool failCleanup)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        using var first = new CancellationTokenSource();
        using var later = new CancellationTokenSource();
        using var application = !multiCluster && failCleanup ? new SharpLinkRuntimeContextBuilder().Build() : null;
        var failure = failCleanup ? new IOException("transport cleanup failed") : null;
        var factory = new DelayedClientFactory(failure);
        var services = NewHostServices();
        if (multiCluster)
        {
            services.AddSharpLinkMultiClusterClient(builder => builder
                .UseGeneratedDiscoverySources(FixedGeneratedManifestSource.Empty, FixedGeneratedClusterRouteSource.Empty)
                .UseRequestTimeout()
                .AddCluster("worker", child => child.UseTransport(factory), slot => slot.AllowDynamicContracts = true));
        }
        else
        {
            if (application is null)
                services.AddSharpLink();
            services.AddSharpLinkClient(builder =>
            {
                if (application is not null)
                    builder.UseRuntimeContext(application);
                builder.UseTransport(factory).UseRequestTimeout();
            });
        }

        await using var provider = services.BuildServiceProvider();
        var hosted = provider.GetServices<IHostedService>()
            .Single(service => service.GetType().Assembly == typeof(ISharpLinkClientAccessor).Assembly);
        var cleanup = (IAsyncDisposable)hosted;
        await hosted.StartAsync(ct);
        var runtime = application ?? provider.GetService<SharpLinkRuntimeContext>();
        application?.Dispose();
        factory.Reenter = () => hosted.StopAsync(CancellationToken.None);

        Task shared;
        Task disposal;
        try
        {
            var initial = disposeFirst ? cleanup.DisposeAsync().AsTask() : hosted.StopAsync(first.Token);
            await factory.Entered.Task.WaitAsync(ct);
            shared = hosted.StopAsync(CancellationToken.None);
            var another = hosted.StopAsync(later.Token);
            disposal = provider.DisposeAsync().AsTask();
            later.Cancel();
            await AssertCancelledWait(another, later.Token);
            if (!disposeFirst)
            {
                first.Cancel();
                await AssertCancelledWait(initial, first.Token);
            }
            else
                Require(ReferenceEquals(initial, shared), "Disposal and a later stop must join one cleanup.");

            Require(!shared.IsCompleted && !disposal.IsCompleted && ReferenceEquals(shared, factory.ReentrantStop),
                "Neither a caller's cancellation nor reentrant stop may end the physical cleanup.");
            if (runtime is not null)
                runtime.Buffers.Return(runtime.Buffers.Rent());
        }
        finally { factory.Release.TrySetResult(); }

        await CheckCleanup(shared);
        await CheckCleanup(disposal);
        await CheckCleanup(hosted.StopAsync(CancellationToken.None));
        await CheckCleanup(cleanup.DisposeAsync().AsTask());
        Require(factory.Disposals == 1, "Only one cleanup may release the factory.");
        if (runtime is not null)
            AssertRuntimeReleased(runtime);

        async Task AssertCancelledWait(Task wait, CancellationToken token)
        {
            try { await wait.WaitAsync(ct); }
            catch (OperationCanceledException error) when (error.CancellationToken == token) { return; }
            throw new InvalidOperationException("Stop did not preserve this caller's cancellation.");
        }

        async Task CheckCleanup(Task task)
        {
            try { await task.WaitAsync(ct); }
            catch (IOException error) when (ReferenceEquals(error, failure)) { return; }
            Require(failure is null, "The shared stop lost the original transport error.");
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ChildFactoryReentryJoinsTheOriginalCoordinatorStop(bool failCleanup)
    {
        var failure = failCleanup ? new IOException("child transport cleanup failed") : null;
        var factory = new DelayedClientFactory(failure);
        // An unstarted real child reaches factory disposal without an earlier
        // asynchronous boundary. Reenter the coordinator on that same stack.
        var coordinator = SharpLinkMultiClusterClientBuilder.Create()
            .UseGeneratedDiscoverySources(FixedGeneratedManifestSource.Empty, FixedGeneratedClusterRouteSource.Empty)
            .UseRequestTimeout()
            .AddCluster("worker", child => child.UseTransport(factory), slot => slot.AllowDynamicContracts = true)
            .Build();
        factory.Reenter = () => coordinator.DisposeAsync().AsTask();
        var stop = coordinator.StopAsync().AsTask();
        try
        {
            Require(factory.Entered.Task.IsCompletedSuccessfully && !stop.IsCompleted &&
                    ReferenceEquals(factory.ReentrantStop, stop),
                "Reentry from the child must observe the original, still running coordinator stop.");
        }
        finally { factory.Release.TrySetResult(); }

        foreach (var task in new[] { stop, factory.ReentrantStop!, coordinator.StopAsync().AsTask() })
        {
            try { await task.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (IOException error) when (ReferenceEquals(error, failure)) { continue; }
            Require(failure is null, "Every joiner must receive the original child failure.");
        }
        Require(factory.Disposals == 1 && coordinator.LifecycleState == SharpLinkClientLifecycleState.Stopped,
            "Child disposal and coordinator shutdown must each finish exactly once.");
    }

    private sealed class DelayedClientFactory(IOException? failure) : IClientTransportFactory
    {
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Func<Task>? Reenter;
        internal Task? ReentrantStop;
        internal int Disposals;

        public ValueTask<ITransportConnection> ConnectAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromException<ITransportConnection>(new IOException("offline"));

        public async ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref Disposals);
            ReentrantStop = Reenter!();
            Entered.TrySetResult();
            await Release.Task;
            if (failure is not null)
                throw failure;
        }
    }
}
