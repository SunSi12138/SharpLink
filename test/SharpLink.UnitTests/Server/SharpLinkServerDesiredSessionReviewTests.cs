using System.Net;
using SharpLink.Sdk;
using SharpLink.Server;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.UnitTests.Server;

public sealed class SharpLinkServerDesiredSessionReviewTests
{
    [Test]
    public async Task FutureOnlyShouldNotCreateHandshakeCatchUpIntent()
    {
        await using var server = CreateServer();
        var control = (ISharpLinkServerDesiredSessionControl)server;
        var pinned = control.DesiredSession;
        var configuration = NextConfiguration(pinned);
        await EnsureThrows<OperationCanceledException>(async () =>
            await control.TryPublishDesiredSessionAsync(
                configuration, SharpLinkSessionRolloutMode.RollingRefresh,
                new CancellationToken(canceled: true)));
        Ensure(control.DesiredSession == pinned && !server.TryCreateRollingSessionRefreshRequest(pinned, out _),
            "cancellation before publication neither advances the desired snapshot nor creates rollout intent");

        var published = (await server.TryPublishDesiredSessionAsync(
            configuration, SharpLinkSessionRolloutMode.FutureOnly)).RequirePublished();
        Ensure(!server.TryCreateRollingSessionRefreshRequest(pinned, out _),
            "a session pinned before a FutureOnly publication must not receive handshake catch-up refresh intent");

        var rolling = await server.TryPublishDesiredSessionAsync(
            configuration,
            SharpLinkSessionRolloutMode.RollingRefresh);
        Ensure(rolling.RequirePublished() == published,
            "same-config RollingRefresh should be accepted without advancing desired generation");
        Ensure(server.TryCreateRollingSessionRefreshRequest(pinned, out var request) &&
               request.DesiredGeneration == published.Generation,
            "explicit RollingRefresh should create catch-up intent for the already-published generation");
    }

    [Test]
    public async Task SameGenerationRollingRefreshShouldRescanAfterPreviousScanCompletes()
    {
        await using var server = CreateServer();
        var initial = ((ISharpLinkServerDesiredSessionControl)server).DesiredSession;
        var configuration = NextConfiguration(initial);
        (await server.TryPublishDesiredSessionAsync(configuration, SharpLinkSessionRolloutMode.FutureOnly)).RequirePublished();

        var scans = 0;
        server._desiredSessionRolloutTestHook = (_, _) =>
        {
            Interlocked.Increment(ref scans);
            return ValueTask.CompletedTask;
        };
        try
        {
            var first = await server.TryPublishDesiredSessionAsync(
                configuration,
                SharpLinkSessionRolloutMode.RollingRefresh);
            var second = await server.TryPublishDesiredSessionAsync(
                configuration,
                SharpLinkSessionRolloutMode.RollingRefresh);

            Ensure(first.Succeeded && second.Succeeded && scans == 2,
                "each completed same-generation RollingRefresh request should be able to start a fresh stale-session scan");
        }
        finally
        {
            server._desiredSessionRolloutTestHook = null;
        }
    }

    [Test]
    public async Task CallerCancellationShouldNotCancelServerOwnedRollingRefresh()
    {
        await using var server = CreateServer();
        var configuration = NextConfiguration(((ISharpLinkServerDesiredSessionControl)server).DesiredSession);
        (await server.TryPublishDesiredSessionAsync(configuration, SharpLinkSessionRolloutMode.FutureOnly)).RequirePublished();

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scans = 0;
        server._desiredSessionRolloutTestHook = async (_, token) =>
        {
            Interlocked.Increment(ref scans);
            entered.TrySetResult();
            await release.Task.WaitAsync(token).ConfigureAwait(false);
        };

        try
        {
            using var callerCancellation = new CancellationTokenSource();
            var cancelledWait = server.TryPublishDesiredSessionAsync(
                configuration,
                SharpLinkSessionRolloutMode.RollingRefresh,
                callerCancellation.Token).AsTask();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            callerCancellation.Cancel();
            await EnsureThrows<OperationCanceledException>(async () => await cancelledWait.ConfigureAwait(false));

            release.TrySetResult();
            var join = await server.TryPublishDesiredSessionAsync(
                configuration,
                SharpLinkSessionRolloutMode.RollingRefresh);
            var retry = await server.TryPublishDesiredSessionAsync(
                configuration,
                SharpLinkSessionRolloutMode.RollingRefresh);

            Ensure(join.Succeeded && retry.Succeeded && scans >= 2,
                "caller cancellation must leave the server-owned rollout able to finish and a later same-generation retry able to rescan");
        }
        finally
        {
            release.TrySetResult();
            server._desiredSessionRolloutTestHook = null;
        }
    }

    [Test]
    public async Task StoppedServerShouldReturnStructuredLifecycleClosed()
    {
        await using var server = CreateServer();
        var control = (ISharpLinkServerDesiredSessionControl)server;
        var initial = control.DesiredSession;
        var configuration = NextConfiguration(initial);
        await server.StopAsync(TimeSpan.Zero);

        var result = await server.TryPublishDesiredSessionAsync(configuration);

        var direct = await control.TryPublishDesiredSessionAsync(configuration, SharpLinkSessionRolloutMode.RollingRefresh);
        await EnsureThrows<ArgumentOutOfRangeException>(async () =>
            await server.TryPublishDesiredSessionAsync(configuration, (SharpLinkSessionRolloutMode)byte.MaxValue));
        Ensure(!result.Succeeded && result.Snapshot is null &&
               result.FailureCode == SharpLinkRuntimeConfigurationUpdateFailureCode.LifecycleClosed &&
               !direct.Succeeded && direct.Snapshot is null &&
               direct.FailureCode == SharpLinkRuntimeConfigurationUpdateFailureCode.LifecycleClosed &&
               control.DesiredSession == initial,
            "stopped desired-session publication should reject without changing its snapshot");
    }

    [Test]
    public async Task CustomServerShouldReturnStructuredUnsupportedAndKeepInvalidInputExceptional()
    {
        ISharpLinkServer server = new CustomServer();
        var valid = new SharpLinkServerDesiredSessionConfiguration
        {
            MaxFramePayloadBytes = SharpLinkProtocolOptions.MinMaxFramePayloadBytes
        };

        var result = await server.TryPublishDesiredSessionAsync(valid);
        Ensure(server is not ISharpLinkServerDesiredSessionControl &&
               typeof(ISharpLinkServer).GetProperty(nameof(ISharpLinkServerDesiredSessionControl.DesiredSession)) is null &&
               typeof(ISharpLinkServer).GetMethod("PublishDesiredSessionAsync") is null,
            "desired session inspection and publication are optional");
        Ensure(!result.Succeeded && result.Snapshot is null &&
               result.FailureCode == SharpLinkRuntimeConfigurationUpdateFailureCode.UnsupportedByImplementation,
            "custom ISharpLinkServer should receive explicit unsupported result");

        var cancelled = new CancellationToken(canceled: true);
        var publication = server.TryPublishDesiredSessionAsync(valid, cancellationToken: cancelled);
        Ensure(publication.IsCanceled, "a pre-cancelled publication should not require a server capability");
        try
        {
            await publication;
            throw new InvalidOperationException("Expected cancellation.");
        }
        catch (OperationCanceledException error)
        {
            Ensure(error.CancellationToken == cancelled, "publication should preserve the caller's cancellation token");
        }
        await EnsureThrows<ArgumentOutOfRangeException>(async () =>
            await server.TryPublishDesiredSessionAsync(valid, (SharpLinkSessionRolloutMode)byte.MaxValue, cancelled));

        await EnsureThrows<ArgumentNullException>(async () => await server.TryPublishDesiredSessionAsync(null!));
        await EnsureThrows<ArgumentOutOfRangeException>(async () =>
            await server.TryPublishDesiredSessionAsync(valid, (SharpLinkSessionRolloutMode)byte.MaxValue));
        await EnsureThrows<ArgumentOutOfRangeException>(async () =>
            await server.TryPublishDesiredSessionAsync(new SharpLinkServerDesiredSessionConfiguration
            {
                MaxFramePayloadBytes = 1
            }));
    }

    private static SharpLinkServerDesiredSessionConfiguration NextConfiguration(
        SharpLinkServerDesiredSessionSnapshot current)
        => new()
        {
            MaxFramePayloadBytes = Math.Max(
                SharpLinkProtocolOptions.MinMaxFramePayloadBytes,
                current.Configuration.MaxFramePayloadBytes / 2)
        };

    private static SharpLinkServer CreateServer()
        => (SharpLinkServer)SharpLinkServerBuilder.Create()
            .UseGeneratedManifestSource(FixedGeneratedManifestSource.Empty)
            .UseTransport(new NoopListener())
            .Build();

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private static async Task EnsureThrows<TException>(Func<Task> action)
        where TException : Exception
    {
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (TException)
        {
            return;
        }
        throw new InvalidOperationException($"Expected {typeof(TException).Name}.");
    }

    private sealed class NoopListener : IServerTransportListener
    {
        public EndPoint? LocalEndPoint => null;
        public ValueTask<ITransportConnection> AcceptAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromException<ITransportConnection>(new NotSupportedException());
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class CustomServer : ISharpLinkServer
    {
        public SharpLinkServerLifecycleState LifecycleState => SharpLinkServerLifecycleState.Created;
        public SharpLinkHealthStatus HealthStatus => SharpLinkHealthStatus.Unhealthy;
        public ValueTask StartAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public Task WaitForShutdownAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask StopAsync(TimeSpan gracefulTimeout, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
