using System.Reflection;
using SharpLink.Client;
using SharpLink.Sdk;
using SharpLink.Server;

namespace SharpLink.UnitTests;

public sealed class RuntimeConfigurationUnsupportedImplementationTests
{
    [Test]
    public void CustomClientShouldReceiveStructuredUnsupportedResult()
    {
        ISharpLinkClient client = new CustomClient();
        Ensure(!client.TryGetTypedInterceptors(out var registry) && registry is null &&
               CaptureException(() => { _ = client.TypedInterceptors; }) is NotSupportedException,
            "opt-out discovers no registry while the old explicit client getter keeps its exception");

        Ensure(!client.TryGetEndpointSelectionPolicySnapshot(out var selection) && selection == default &&
               client.TryUpdateLoadBalancing(SharpLinkLoadBalancingStrategy.RoundRobin).FailureCode ==
                   SharpLinkRuntimeConfigurationUpdateFailureCode.UnsupportedByImplementation &&
               CaptureException(() => client.TryUpdateLoadBalancing((SharpLinkLoadBalancingStrategy)int.MaxValue))
                   is ArgumentOutOfRangeException &&
               CaptureException(() => client.TryUpdateEndpointSelector(null!)) is ArgumentNullException,
            "endpoint selection discovery and validation do not require the built-in client");

        var fixedPool = client.TryUpdateFixedConnectionPoolSizing(1, 2);
        var clusterPool = client.TryUpdateClusterConnectionPoolSizing(3, 2);
        var invalidFixed = CaptureException(() => client.TryUpdateFixedConnectionPoolSizing(2, 1));
        var invalidCluster = CaptureException(() => client.TryUpdateClusterConnectionPoolSizing(1, 2));
        Ensure(fixedPool.FailureCode == SharpLinkRuntimeConfigurationUpdateFailureCode.UnsupportedByImplementation &&
               clusterPool.FailureCode == SharpLinkRuntimeConfigurationUpdateFailureCode.UnsupportedByImplementation &&
               invalidFixed is ArgumentException && invalidCluster is ArgumentOutOfRangeException,
            "pool sizing validates argument shape before reporting external opt-out");

        var remotePreference = client.TrySetResponseCompressionPreferenceAsync(false, new CancellationToken(true));
        Ensure(remotePreference.IsCompletedSuccessfully &&
               remotePreference.Result.FailureCode == SharpLinkRuntimeConfigurationUpdateFailureCode.UnsupportedByImplementation,
            "an unsupported remote preference reports its typed code without observing the wait token");

        var replacement = client.TryReplaceInterceptors(UnobservedInterceptors<ISharpLinkClientInterceptor>());
        var nullReplacement = CaptureException(() => client.TryReplaceInterceptors(null!));
        Ensure(replacement.FailureCode == SharpLinkRuntimeConfigurationUpdateFailureCode.UnsupportedByImplementation &&
               nullReplacement is ArgumentNullException,
            "client replacement checks null but does not enumerate for an unsupported implementation");

        var breaker = client.TryUpdateCircuitBreaker(new UnobservedBreakerOptions());
        var disableBreaker = client.TryDisableCircuitBreaker();
        var disableAdmission = client.TryDisableEndpointAdmissionPolicy();
        var nullBreaker = CaptureException(() => client.TryUpdateCircuitBreaker(null!));
        var nullAdmission = CaptureException(() => client.TryUpdateEndpointAdmissionPolicy(null!));
        Ensure(breaker.FailureCode == SharpLinkRuntimeConfigurationUpdateFailureCode.UnsupportedByImplementation &&
               disableBreaker.FailureCode == SharpLinkRuntimeConfigurationUpdateFailureCode.UnsupportedByImplementation &&
               disableAdmission.FailureCode == SharpLinkRuntimeConfigurationUpdateFailureCode.UnsupportedByImplementation &&
               nullBreaker is ArgumentNullException && nullAdmission is ArgumentNullException,
            "optional endpoint groups validate null and never touch unsupported user getters");

        var retry = client.TryUpdateRetryPolicy(new UnobservedRetryOptions());
        var disableRetry = client.TryDisableRetry();
        var nullRetry = CaptureException(() => client.TryUpdateRetryPolicy((ISharpLinkRetryOptions)null!));
        Ensure(retry.FailureCode == SharpLinkRuntimeConfigurationUpdateFailureCode.UnsupportedByImplementation &&
               disableRetry.FailureCode == SharpLinkRuntimeConfigurationUpdateFailureCode.UnsupportedByImplementation &&
               nullRetry is ArgumentNullException,
            "retry opt-out checks null but never evaluates an unsupported implementation's options getters");

        var heartbeat = client.TryUpdateHeartbeat(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10));
        var interval = client.TryUpdateHeartbeatInterval(TimeSpan.FromSeconds(5));
        var timeout = client.TryUpdateHeartbeatTimeout(TimeSpan.FromSeconds(10));
        var invalidHeartbeat = CaptureException(() =>
            client.TryUpdateHeartbeat(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(5)));
        var invalidInterval = CaptureException(() => client.TryUpdateHeartbeatInterval(TimeSpan.Zero));
        var invalidTimeoutArgument = CaptureException(() => client.TryUpdateHeartbeatTimeout(TimeSpan.Zero));
        Ensure(heartbeat.FailureCode == SharpLinkRuntimeConfigurationUpdateFailureCode.UnsupportedByImplementation &&
               interval.FailureCode == SharpLinkRuntimeConfigurationUpdateFailureCode.UnsupportedByImplementation &&
               timeout.FailureCode == SharpLinkRuntimeConfigurationUpdateFailureCode.UnsupportedByImplementation &&
               invalidHeartbeat is ArgumentException &&
               invalidInterval is ArgumentOutOfRangeException && invalidTimeoutArgument is ArgumentOutOfRangeException,
            "heartbeat shape validation precedes capability dispatch without reading a missing snapshot");

        var reconnect = client.TryUpdateReconnectPolicy(new SharpLinkReconnectPolicy(
            TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(1), 2d, 1d, 1d, TimeSpan.Zero));
        var nullReconnect = CaptureException(() => client.TryUpdateReconnectPolicy(null!));
        Ensure(reconnect.FailureCode == SharpLinkRuntimeConfigurationUpdateFailureCode.UnsupportedByImplementation &&
               nullReconnect is ArgumentNullException,
            "reconnect validates the policy argument before reporting a custom opt-out");

        var result = client.TryUpdateRequestTimeout(TimeSpan.FromSeconds(1));
        var disable = client.TryDisableRequestTimeout();
        var invalidTimeout = CaptureException(() => client.TryUpdateRequestTimeout(TimeSpan.Zero));
        var compression = client.TryUpdateRequestCompressionPolicy(new SharpLinkCompressionSendPolicy());
        var invalidCompression = CaptureException(() => client.TryUpdateRequestCompressionPolicy(
            new SharpLinkCompressionSendPolicy { MinimumSavingsRatio = double.NaN }));
        Ensure(compression.FailureCode == SharpLinkRuntimeConfigurationUpdateFailureCode.UnsupportedByImplementation &&
               invalidCompression is ArgumentOutOfRangeException,
            "request compression validates inputs before reporting a custom opt-out");
        Ensure(disable.FailureCode == SharpLinkRuntimeConfigurationUpdateFailureCode.UnsupportedByImplementation &&
               invalidTimeout is ArgumentOutOfRangeException,
            "request-timeout opt-out returns typed rejection only after common parameter validation");
        var flushResult = client.TryUpdateRpcSessionFlushPolicy(
            4096,
            TimeSpan.FromMilliseconds(5));
        var invalidFlush = CaptureException(() =>
            client.TryUpdateRpcSessionFlushPolicy(0, TimeSpan.FromMilliseconds(1)));

        Ensure(!result.Succeeded &&
               result.FailureCode == SharpLinkRuntimeConfigurationUpdateFailureCode.UnsupportedByImplementation,
            "custom client should receive explicit non-throwing unsupported result");
        Ensure(!flushResult.Succeeded &&
               flushResult.FailureCode == SharpLinkRuntimeConfigurationUpdateFailureCode.UnsupportedByImplementation,
            "custom client flush update should receive explicit non-throwing unsupported result");
        Ensure(invalidFlush is ArgumentOutOfRangeException,
            "invalid custom-client flush input must remain a parameter exception");
    }

    [Test]
    public void CustomServerShouldReceiveStructuredUnsupportedResult()
    {
        ISharpLinkServer server = new CustomServer();
        Ensure(!server.TryGetTypedInterceptors(out var registry) && registry is null &&
               CaptureException(() => { _ = server.TypedInterceptors; }) is NotSupportedException,
            "opt-out discovers no registry while the old explicit server getter keeps its exception");

        var replacement = server.TryReplaceInterceptors(UnobservedInterceptors<ISharpLinkServerInterceptor>());
        var nullReplacement = CaptureException(() => server.TryReplaceInterceptors(null!));
        Ensure(replacement.FailureCode == SharpLinkRuntimeConfigurationUpdateFailureCode.UnsupportedByImplementation &&
               nullReplacement is ArgumentNullException,
            "server replacement checks null but does not enumerate for an unsupported implementation");

        var result = server.TryDisableAdmissionControl();
        var admissionConfigureCalls = 0;
        var admissionEnable = server.TryEnableAdmissionControl(_ => admissionConfigureCalls++);
        var admissionUpdate = server.TryUpdateAdmissionControl(_ => admissionConfigureCalls++);
        var nullAdmissionConfigure = CaptureException(() => server.TryUpdateAdmissionControl(null!));
        var legacyAdmission = CaptureException(() => server.EnableAdmissionControl(_ => admissionConfigureCalls++));
        Ensure(admissionEnable.FailureCode == SharpLinkRuntimeConfigurationUpdateFailureCode.UnsupportedByImplementation &&
               admissionUpdate.FailureCode == SharpLinkRuntimeConfigurationUpdateFailureCode.UnsupportedByImplementation &&
               nullAdmissionConfigure is ArgumentNullException && legacyAdmission is NotSupportedException &&
               admissionConfigureCalls == 0, "unsupported business admission validates null but never runs user code");

        var compression = server.TryUpdateResponseCompressionPolicy(new SharpLinkCompressionSendPolicy());
        var invalidCompression = CaptureException(() => server.TryUpdateResponseCompressionPolicy(
            new SharpLinkCompressionSendPolicy { MinimumSavingsRatio = double.NaN }));
        Ensure(compression.FailureCode == SharpLinkRuntimeConfigurationUpdateFailureCode.UnsupportedByImplementation &&
               invalidCompression is ArgumentOutOfRangeException,
            "response compression should validate inputs before reporting missing custom support");
        var configured = 0;
        var connectionAdmission = server.TryUpdateConnectionAdmission(_ => configured++);
        Ensure(connectionAdmission.FailureCode == SharpLinkRuntimeConfigurationUpdateFailureCode.UnsupportedByImplementation &&
               configured == 0, "unsupported connection admission does not execute consumer code");

        var capacity = server.TryUpdateCallCapacity(1, 1);
        var invalidCapacity = CaptureException(() => server.TryUpdateCallCapacity(0, 1));
        Ensure(capacity.FailureCode == SharpLinkRuntimeConfigurationUpdateFailureCode.UnsupportedByImplementation &&
               invalidCapacity is ArgumentOutOfRangeException,
            "call capacity validates primitive limits before reporting a custom opt-out");

        var flushResult = server.TryUpdateRpcSessionFlushPolicy(
            4096,
            TimeSpan.FromMilliseconds(5));
        var invalidFlush = CaptureException(() =>
            server.TryUpdateRpcSessionFlushPolicy(0, TimeSpan.FromMilliseconds(1)));

        Ensure(!result.Succeeded &&
               result.FailureCode == SharpLinkRuntimeConfigurationUpdateFailureCode.UnsupportedByImplementation,
            "custom server should receive explicit non-throwing unsupported result");
        Ensure(!flushResult.Succeeded &&
               flushResult.FailureCode == SharpLinkRuntimeConfigurationUpdateFailureCode.UnsupportedByImplementation,
            "custom server flush update should receive explicit non-throwing unsupported result");
        Ensure(invalidFlush is ArgumentOutOfRangeException,
            "invalid custom-server flush input must remain a parameter exception");
    }

    private static IEnumerable<T> UnobservedInterceptors<T>()
        => System.Linq.Enumerable.Select<int, T>([0], static _ =>
            throw new InvalidOperationException("an unsupported implementation must not read the iterator"));

    private static Exception CaptureException(Action action)
    {
        try
        {
            action();
            throw new Exception("expected exception");
        }
        catch (Exception exception)
        {
            return exception;
        }
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new Exception($"assert failed: {message}");
    }

    private sealed class UnobservedBreakerOptions : ISharpLinkCircuitBreakerOptions
    {
        public int MinimumThroughput => throw new InvalidOperationException("must not read unsupported options");
        public double FailureRatio => throw new InvalidOperationException("must not read unsupported options");
        public TimeSpan SamplingDuration => throw new InvalidOperationException("must not read unsupported options");
        public TimeSpan BreakDuration => throw new InvalidOperationException("must not read unsupported options");
        public int HalfOpenMaxCalls => throw new InvalidOperationException("must not read unsupported options");
    }

    private sealed class UnobservedRetryOptions : ISharpLinkRetryOptions
    {
        public int MaxAttempts => throw new InvalidOperationException("must not read unsupported options");
        public TimeSpan InitialBackoff => throw new InvalidOperationException("must not read unsupported options");
        public TimeSpan MaxBackoff => throw new InvalidOperationException("must not read unsupported options");
        public double JitterRatio => throw new InvalidOperationException("must not read unsupported options");
    }

    private sealed class CustomClient : SharpLink.Testing.UnobservedClientLifecycle, ISharpLinkClient
    {

        public ValueTask ConnectAsync(CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        public ValueTask StopAsync(CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        public ValueTask<SharpLinkHealthCheckResult> CheckHealthAsync(
            CancellationToken cancellationToken = default)
            => ValueTask.FromException<SharpLinkHealthCheckResult>(new NotSupportedException());

        public TContract Get<TContract>() where TContract : IService
            => throw new NotSupportedException();

        public SharpLinkAssemblyRegistrationResult RegisterAssembly(Assembly assembly)
            => throw new NotSupportedException();

        public ValueTask<SharpLinkAssemblyUnregisterResult> UnregisterAssemblyAsync(
            Assembly assembly,
            TimeSpan gracefulTimeout,
            CancellationToken cancellationToken = default)
            => ValueTask.FromException<SharpLinkAssemblyUnregisterResult>(new NotSupportedException());

        public ValueTask<SharpLinkAssemblyReplacementResult> ReplaceAssemblyAsync(
            Assembly oldAssembly,
            Assembly newAssembly,
            TimeSpan gracefulTimeout,
            CancellationToken cancellationToken = default)
            => ValueTask.FromException<SharpLinkAssemblyReplacementResult>(new NotSupportedException());

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class CustomServer : ISharpLinkServer
    {
        public SharpLinkServerLifecycleState LifecycleState => SharpLinkServerLifecycleState.Created;

        public SharpLinkHealthStatus HealthStatus => SharpLinkHealthStatus.Unhealthy;

        public ValueTask StartAsync(CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        public Task WaitForShutdownAsync(CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public ValueTask StopAsync(
            TimeSpan gracefulTimeout,
            CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        public SharpLinkAssemblyRegistrationResult RegisterAssembly(Assembly assembly)
            => throw new NotSupportedException();

        public ValueTask<SharpLinkAssemblyUnregisterResult> UnregisterAssemblyAsync(
            Assembly assembly,
            TimeSpan gracefulTimeout,
            CancellationToken cancellationToken = default)
            => ValueTask.FromException<SharpLinkAssemblyUnregisterResult>(new NotSupportedException());

        public ValueTask<SharpLinkAssemblyReplacementResult> ReplaceAssemblyAsync(
            Assembly oldAssembly,
            Assembly newAssembly,
            TimeSpan gracefulTimeout,
            CancellationToken cancellationToken = default)
            => ValueTask.FromException<SharpLinkAssemblyReplacementResult>(new NotSupportedException());

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
