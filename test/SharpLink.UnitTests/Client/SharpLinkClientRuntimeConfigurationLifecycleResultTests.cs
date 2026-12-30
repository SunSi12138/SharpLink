using Microsoft.Extensions.Logging;
using SharpLink.Client;
using SharpLink.Runtime;

namespace SharpLink.UnitTests.Client;

[NotInParallel]
public sealed class SharpLinkClientRuntimeConfigurationLifecycleResultTests
{
    [Test]
    public async Task RunningLifecycleWithConnectionFaultShouldStillAcceptRuntimePublication()
    {
        var transport = new GatedFailingTransportFactory();
        using var loggerFactory = new BlockingSupervisorLoggerFactory();
        await using var client = ClientBuilderTestHelper.Build(
            transport,
            builder => builder.UseLoggerFactory(loggerFactory));

        await client.StartAsync();
        await transport.ConnectStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        transport.ReleaseFailure();
        await loggerFactory.SupervisorFailureLogged.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var reconnect = (ISharpLinkClientReconnectControl)client;
        var typedPolicy = new SharpLinkReconnectPolicy(
            TimeSpan.FromMilliseconds(400), TimeSpan.FromSeconds(2), 2d, 1d, 1d, TimeSpan.Zero);
        var laterPolicy = new SharpLinkReconnectPolicy(
            TimeSpan.FromMilliseconds(800), TimeSpan.FromSeconds(4), 2d, 1d, 1d, TimeSpan.Zero);
        try
        {
            Ensure(client.LifecycleState == SharpLinkClientLifecycleState.Running,
                "connection failure must not close the local runtime lifecycle");
            Ensure(client.ClusterState == SharpLinkClusterState.Unavailable,
                "test must observe the transient legacy connectivity Faulted window");
            Ensure(client.Readiness == SharpLinkReadinessState.NotReady,
                "connection failure should make readiness unavailable independently of lifecycle");

            var timeoutControl = (ISharpLinkClientRequestTimeoutControl)client;
            var before = timeoutControl.GetRequestTimeoutPolicySnapshot();
            var result = client.UpdateRequestTimeout(TimeSpan.FromSeconds(3));

            Ensure(result.Succeeded &&
                   result.FailureCode == SharpLinkRuntimeConfigurationUpdateFailureCode.None,
                "Running lifecycle must continue accepting runtime publication while connectivity is Faulted");
            var after = timeoutControl.GetRequestTimeoutPolicySnapshot();
            Ensure(after.Generation == before.Generation + 1 &&
                   after.Enabled &&
                   after.Timeout == TimeSpan.FromSeconds(3),
                "accepted publication should advance exactly one complete request-timeout generation");

            var secondTimeout = timeoutControl.UpdateRequestTimeout(TimeSpan.FromSeconds(4));
            var updatedTimeout = timeoutControl.GetRequestTimeoutPolicySnapshot();
            Ensure(secondTimeout.Succeeded && updatedTimeout.Generation == after.Generation + 1 &&
                   updatedTimeout.Timeout == TimeSpan.FromSeconds(4),
                "facade and explicit capability publish and observe the same generation during transient connectivity fault");
            Ensure(timeoutControl.DisableRequestTimeout().Succeeded,
                "disabling through the optional capability uses that same open lifecycle");
            var disabled = timeoutControl.GetRequestTimeoutPolicySnapshot();
            Ensure(disabled.Generation == updatedTimeout.Generation + 1 && !disabled.Enabled &&
                   client.DisableRequestTimeout().Succeeded &&
                   timeoutControl.GetRequestTimeoutPolicySnapshot() == disabled,
                "explicit and facade disable see one generation and a second disable is a no-op");

            Ensure(client is ISharpLinkRpcSessionFlushControl, "built-in client exposes optional flush control");
            var flush = (ISharpLinkRpcSessionFlushControl)client;
            var oldFlush = flush.GetRpcSessionFlushPolicySnapshot();
            client.UpdateRpcSessionFlushPolicy(4096, TimeSpan.FromMilliseconds(2)).RequirePublished();
            var firstFlush = flush.GetRpcSessionFlushPolicySnapshot();
            Ensure(firstFlush.Generation == oldFlush.Generation + 1 &&
                   firstFlush.FlushSizeThreshold == 4096 && firstFlush.MaxLatency == TimeSpan.FromMilliseconds(2),
                "the extension uses the canonical Running-lifecycle rule even with transient connectivity Faulted");
            var nextFlush = flush.UpdateRpcSessionFlushPolicy(8192, TimeSpan.FromMilliseconds(3));
            Ensure(nextFlush.Succeeded && flush.GetRpcSessionFlushPolicySnapshot().Generation == firstFlush.Generation + 1,
                "explicit capability publication uses the same generation and lifecycle as the extension");

            var compression = (ISharpLinkClientRequestCompressionControl)client;
            client.UpdateRequestCompressionPolicy(new SharpLinkCompressionSendPolicy { Enabled = false }).RequirePublished();
            Ensure(compression.UpdateRequestCompressionPolicy(
                    new SharpLinkCompressionSendPolicy { Enabled = true }).Succeeded,
                "extension and capability request compression share the open lifecycle during transient connectivity Faulted");

            Ensure(client.UpdateReconnectPolicy(typedPolicy).Succeeded &&
                   ReferenceEquals(reconnect.GetReconnectPolicy(), typedPolicy),
                "typed reconnect publication accepts an open lifecycle during transient connectivity Faulted");
            Ensure(reconnect.UpdateReconnectPolicy(laterPolicy).Succeeded &&
                   ReferenceEquals(reconnect.GetReconnectPolicy(), laterPolicy),
                "facade and explicit reconnect capability observe the same open lifecycle and last published policy");

            var heartbeat = (ISharpLinkClientHeartbeatControl)client;
            Ensure(heartbeat.UpdateHeartbeat(TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(20)).Succeeded,
                "typed heartbeat publication accepts an open lifecycle during transient connectivity Faulted");
            client.UpdateHeartbeatTimeout(TimeSpan.FromSeconds(25)).RequirePublished();
            var heartbeatPolicy = heartbeat.GetHeartbeatConfigurationSnapshot();
            Ensure(heartbeatPolicy.Interval == TimeSpan.FromSeconds(8) &&
                   heartbeatPolicy.Timeout == TimeSpan.FromSeconds(25),
                "heartbeat partial publication uses the same open lifecycle and preserves the other value");

            var retry = (ISharpLinkClientRetryControl)client;
            client.UpdateRetryPolicy(new SharpLinkRetryOptions { MaxAttempts = 2 }).RequirePublished();
            Ensure(retry.GetRetryPolicySnapshot().Kind == SharpLinkRetryPolicyKind.BuiltIn &&
                   retry.DisableRetry().Succeeded &&
                   retry.GetRetryPolicySnapshot().Kind == SharpLinkRetryPolicyKind.Disabled,
                "facade and explicit retry capability accept an open lifecycle during transient connectivity Faulted");

            var breaker = (ISharpLinkClientCircuitBreakerControl)client;
            client.UpdateCircuitBreaker(new SharpLinkCircuitBreakerOptions()).RequirePublished();
            Ensure(breaker.GetCircuitBreakerPolicySnapshot().Enabled &&
                   breaker.DisableCircuitBreaker().Succeeded &&
                   !breaker.GetCircuitBreakerPolicySnapshot().Enabled,
                "facade and explicit endpoint circuit controls use true lifecycle, not physical Faulted");

            ((ISharpLinkTypedInterceptorRegistryProvider)client).TypedInterceptors.Clear();
            client.TryReplaceInterceptors([]).RequirePublished();
            var replacement = (ISharpLinkInterceptorReplacementControl)client;
            Ensure(replacement.TryReplaceInterceptors([]).Succeeded,
                "transient physical Faulted with a Running client accepts both replacement inputs");

            using var abandonedWait = new CancellationTokenSource();
            abandonedWait.Cancel();
            var remotePreference = client.SetResponseCompressionPreferenceAsync(false, abandonedWait.Token);
            Ensure(remotePreference.IsCompletedSuccessfully,
                "remote preference publication accepts transient physical Faulted, and an empty wait can succeed synchronously");
            (await remotePreference).RequirePublished();

            var pool = (ISharpLinkClientConnectionPoolSizingControl)client;
            var sizing = pool.GetConnectionPoolSizingSnapshot();
            client.UpdateFixedConnectionPoolSizing(sizing.MinConnections, sizing.MaxConnections).RequirePublished();
            Ensure(pool.UpdateFixedConnectionPoolSizing(sizing.MinConnections, sizing.MaxConnections).Succeeded &&
                   pool.GetConnectionPoolSizingSnapshot() == sizing,
                "transient physical Faulted does not separately reject equivalent pool sizing");
        }
        finally
        {
            loggerFactory.Release();
        }

        await client.StopAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Ensure(reconnect.UpdateReconnectPolicy(typedPolicy).FailureCode ==
               SharpLinkRuntimeConfigurationUpdateFailureCode.LifecycleClosed &&
               ReferenceEquals(reconnect.GetReconnectPolicy(), laterPolicy),
            "normal Stop rejects reconnect publication without replacing the last accepted policy");
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new Exception($"assert failed: {message}");
    }

    private sealed class GatedFailingTransportFactory : IClientTransportFactory
    {
        private readonly TaskCompletionSource _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource ConnectStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<ITransportConnection> ConnectAsync(
            CancellationToken cancellationToken = default)
        {
            ConnectStarted.TrySetResult();
            await _release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            throw new IOException("expected structured-result lifecycle connection failure");
        }

        internal void ReleaseFailure() => _release.TrySetResult();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class BlockingSupervisorLoggerFactory : ILoggerFactory
    {
        private readonly BlockingSupervisorLogger _logger = new();

        internal TaskCompletionSource SupervisorFailureLogged => _logger.SupervisorFailureLogged;

        public ILogger CreateLogger(string categoryName) => _logger;

        public void AddProvider(ILoggerProvider provider)
        {
        }

        internal void Release() => _logger.Release();

        public void Dispose() => Release();
    }

    private sealed class BlockingSupervisorLogger : ILogger
    {
        private readonly ManualResetEventSlim _release = new(initialState: false);

        internal TaskCompletionSource SupervisorFailureLogged { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            if (!message.Contains("RunInitialConnectivitySupervisorAsync", StringComparison.Ordinal))
                return;

            SupervisorFailureLogged.TrySetResult();
            _release.Wait(TimeSpan.FromSeconds(5));
        }

        internal void Release() => _release.Set();
    }
}
