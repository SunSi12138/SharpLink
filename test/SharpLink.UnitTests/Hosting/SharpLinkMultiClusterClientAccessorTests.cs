using System.Reflection;
using System.Threading;
using SharpLink.Client;
using SharpLink.Hosting;
using SharpLink.Sdk;

namespace SharpLink.UnitTests.Hosting;

public sealed class SharpLinkMultiClusterClientAccessorTests
{
    [Test]
    public async Task FailedStartupPreservesTheOriginalErrorForRemainingWaiters()
    {
        var accessor = new SharpLinkMultiClusterClientAccessor();
        using var cancellation = new CancellationTokenSource();
        var cancelled = accessor.GetClientAsync(cancellation.Token);
        var remaining = accessor.GetClientAsync();
        cancellation.Cancel();
        try
        {
            await cancelled;
            throw new InvalidOperationException("A cancelled client lookup completed successfully.");
        }
        catch (OperationCanceledException error) when (error.CancellationToken == cancellation.Token)
        {
        }

        var failure = new IOException("Startup failed.");
        accessor.Fail(failure);
        accessor.Stop();
        try
        {
            await remaining;
            throw new InvalidOperationException("The client lookup missed the startup failure.");
        }
        catch (IOException error) when (ReferenceEquals(error, failure))
        {
        }
    }

    [Test]
    public async Task StopShouldRejectLaterPublicationAndReads()
    {
        var accessor = new SharpLinkMultiClusterClientAccessor();
        accessor.Stop();

        await EnsureThrows<InvalidOperationException>(async () => await accessor.GetClientAsync());
        await EnsureThrows<InvalidOperationException>(() =>
        {
            accessor.SetClient(new FakeMultiClusterClient());
            return Task.CompletedTask;
        });
    }

    [Test]
    public async Task ConcurrentHostedStopCallersShouldAwaitTheSameCoordinatorCleanup()
    {
        var accessor = new SharpLinkMultiClusterClientAccessor();
        var service = new SharpLinkMultiClusterClientHostedService(
            SharpLinkMultiClusterClientBuilder.Create().UseGeneratedDiscoverySources(FixedGeneratedManifestSource.Empty, FixedGeneratedClusterRouteSource.Empty),
            accessor,
            Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance);
        var client = new BlockingStopMultiClusterClient();
        typeof(SharpLinkMultiClusterClientHostedService)
            .GetField("_client", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(service, client);

        var first = service.StopAsync(CancellationToken.None);
        await client.StopStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var second = service.StopAsync(CancellationToken.None);
        var returnedBeforeCleanup = second.IsCompleted;
        client.ReleaseStop();
        await Task.WhenAll(first, second);

        if (returnedBeforeCleanup)
            throw new Exception("Concurrent hosted stop callers must join coordinator cleanup.");
    }

    [Test]
    public async Task DuplicateHostedStartShouldNotDisposeTheExistingClient()
    {
        var accessor = new SharpLinkMultiClusterClientAccessor();
        var service = new SharpLinkMultiClusterClientHostedService(
            SharpLinkMultiClusterClientBuilder.Create().UseGeneratedDiscoverySources(FixedGeneratedManifestSource.Empty, FixedGeneratedClusterRouteSource.Empty),
            accessor,
            Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance);
        var client = new DisposalTrackingMultiClusterClient();
        typeof(SharpLinkMultiClusterClientHostedService)
            .GetField("_client", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(service, client);

        Exception? failure = null;
        try
        {
            await service.StartAsync(CancellationToken.None);
        }
        catch (Exception exception)
        {
            failure = exception;
        }

        if (failure is not InvalidOperationException)
            throw new Exception("A second hosted start must be rejected.");
        if (client.DisposeCount != 0)
            throw new Exception("Rejecting a second hosted start must not dispose the existing client.");
        if (!ReferenceEquals(client, typeof(SharpLinkMultiClusterClientHostedService)
                .GetField("_client", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(service)))
        {
            throw new Exception("Rejecting a second hosted start must preserve the existing coordinator owner.");
        }
        if (accessor.GetClientAsync().IsCompleted)
            throw new Exception("Rejecting a second hosted start must not poison the coordinator accessor.");
    }

    private static async Task EnsureThrows<TException>(Func<Task> action) where TException : Exception
    {
        try
        {
            await action();
        }
        catch (TException)
        {
            return;
        }

        throw new Exception($"Expected {typeof(TException).Name}.");
    }

    private class FakeMultiClusterClient : ISharpLinkMultiClusterClient
    {
        private readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public SharpLinkClientLifecycleState LifecycleState => _stopped.Task.IsCompleted
            ? SharpLinkClientLifecycleState.Stopped : SharpLinkClientLifecycleState.Running;
        public SharpLinkReadinessState Readiness => _stopped.Task.IsCompleted
            ? SharpLinkReadinessState.NotReady : SharpLinkReadinessState.Ready;
        public ValueTask StartAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask WaitForReadyAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public Task WaitForShutdownAsync(CancellationToken cancellationToken = default)
            => _stopped.Task.WaitAsync(cancellationToken);

        public ValueTask ConnectAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask StopAsync(CancellationToken cancellationToken = default)
        {
            _stopped.TrySetResult();
            return ValueTask.CompletedTask;
        }

        public SharpLinkClusterState GetClusterRuntimeState(SharpLinkClusterKey cluster) => SharpLinkClusterState.Ready;
        public SharpLinkReadinessState GetClusterReadiness(SharpLinkClusterKey cluster) => SharpLinkReadinessState.Ready;
        public ValueTask WaitForReadyAsync(SharpLinkClusterKey cluster, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;
        public bool TryGetClusterStatus(SharpLinkClusterKey cluster, out SharpLinkClusterStatusSnapshot status)
        {
            status = new(cluster, GetClusterRuntimeState(cluster), GetClusterReadiness(cluster));
            return true;
        }

        public ValueTask<SharpLinkHealthCheckResult> CheckHealthAsync(
            SharpLinkClusterKey cluster,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult(new SharpLinkHealthCheckResult(SharpLinkHealthStatus.Ready));

        public SharpLinkAssemblyRegistrationResult RegisterAssembly(SharpLinkClusterKey cluster, Assembly assembly)
            => SharpLinkAssemblyRegistrationResult.Success();

        public ValueTask<SharpLinkAssemblyUnregisterResult> UnregisterAssemblyAsync(
            SharpLinkClusterKey cluster,
            Assembly assembly,
            TimeSpan gracefulTimeout,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult(new SharpLinkAssemblyUnregisterResult { ReferencesReleased = true });

        public ValueTask<SharpLinkAssemblyReplacementResult> ReplaceAssemblyAsync(
            SharpLinkClusterKey cluster,
            Assembly oldAssembly,
            Assembly newAssembly,
            TimeSpan gracefulTimeout,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult(new SharpLinkAssemblyReplacementResult
            {
                Succeeded = true,
                ReferencesReleased = true
            });

        public virtual ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class DisposalTrackingMultiClusterClient : FakeMultiClusterClient
    {
        internal int DisposeCount { get; private set; }

        public override ValueTask DisposeAsync()
        {
            DisposeCount++;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class BlockingStopMultiClusterClient : ISharpLinkMultiClusterClient
    {
        private readonly TaskCompletionSource _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource StopStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public SharpLinkClientLifecycleState LifecycleState => _release.Task.IsCompleted
            ? SharpLinkClientLifecycleState.Stopped : SharpLinkClientLifecycleState.Draining;
        public SharpLinkReadinessState Readiness => SharpLinkReadinessState.NotReady;
        public ValueTask StartAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromException(new InvalidOperationException("Coordinator is stopping."));
        public ValueTask WaitForReadyAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromException(new InvalidOperationException("Coordinator is stopping."));
        public Task WaitForShutdownAsync(CancellationToken cancellationToken = default)
            => _release.Task.WaitAsync(cancellationToken);
        public ValueTask ConnectAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask StopAsync(CancellationToken cancellationToken = default)
        {
            StopStarted.TrySetResult();
            return new ValueTask(_release.Task);
        }

        public SharpLinkClusterState GetClusterRuntimeState(SharpLinkClusterKey cluster) => SharpLinkClusterState.Stopped;
        public SharpLinkReadinessState GetClusterReadiness(SharpLinkClusterKey cluster) => SharpLinkReadinessState.NotReady;
        public ValueTask WaitForReadyAsync(SharpLinkClusterKey cluster, CancellationToken cancellationToken = default)
            => ValueTask.FromException(new InvalidOperationException());
        public bool TryGetClusterStatus(SharpLinkClusterKey cluster, out SharpLinkClusterStatusSnapshot status)
        {
            status = new(cluster, GetClusterRuntimeState(cluster), GetClusterReadiness(cluster));
            return true;
        }
        public ValueTask<SharpLinkHealthCheckResult> CheckHealthAsync(
            SharpLinkClusterKey cluster,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult(new SharpLinkHealthCheckResult(SharpLinkHealthStatus.Draining));
        public SharpLinkAssemblyRegistrationResult RegisterAssembly(SharpLinkClusterKey cluster, Assembly assembly)
            => default;
        public ValueTask<SharpLinkAssemblyUnregisterResult> UnregisterAssemblyAsync(
            SharpLinkClusterKey cluster,
            Assembly assembly,
            TimeSpan gracefulTimeout,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public ValueTask<SharpLinkAssemblyReplacementResult> ReplaceAssemblyAsync(
            SharpLinkClusterKey cluster,
            Assembly oldAssembly,
            Assembly newAssembly,
            TimeSpan gracefulTimeout,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public ValueTask DisposeAsync() => StopAsync();

        internal void ReleaseStop() => _release.TrySetResult();
    }
}
