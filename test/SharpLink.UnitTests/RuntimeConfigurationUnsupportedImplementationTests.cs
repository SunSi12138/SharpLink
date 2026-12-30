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
        Ensure(client is not ISharpLinkTypedInterceptorRegistryProvider &&
               client is not ISharpLinkInterceptorReplacementControl,
            "the custom client exposes neither registry edits nor chain replacement");

        Ensure(!client.TryGetEndpointSelectionPolicySnapshot(out var selection) && selection == default &&
               client.UpdateLoadBalancing(SharpLinkLoadBalancingStrategy.RoundRobin).FailureCode ==
                   SharpLinkRuntimeConfigurationUpdateFailureCode.UnsupportedByImplementation &&
               CaptureException(() => client.UpdateLoadBalancing((SharpLinkLoadBalancingStrategy)int.MaxValue))
                   is ArgumentOutOfRangeException &&
               CaptureException(() => client.UpdateEndpointSelector(null!)) is ArgumentNullException,
            "endpoint selection discovery and validation do not require the built-in client");

        Ensure(client is not ISharpLinkClientConnectionPoolSizingControl,
            "a custom client can omit connection-pool inspection and updates");
        var fixedPool = client.UpdateFixedConnectionPoolSizing(1, 2);
        var clusterPool = client.UpdateClusterConnectionPoolSizing(3, 2);
        var invalidFixed = CaptureException(() => client.UpdateFixedConnectionPoolSizing(2, 1));
        var invalidCluster = CaptureException(() => client.UpdateClusterConnectionPoolSizing(1, 2));
        Ensure(fixedPool.FailureCode == SharpLinkRuntimeConfigurationUpdateFailureCode.UnsupportedByImplementation &&
               clusterPool.FailureCode == SharpLinkRuntimeConfigurationUpdateFailureCode.UnsupportedByImplementation &&
               invalidFixed is ArgumentException && invalidCluster is ArgumentOutOfRangeException,
            "pool sizing validates argument shape before reporting external opt-out");

        var remotePreference = client.SetResponseCompressionPreferenceAsync(false, new CancellationToken(true));
        Ensure(remotePreference.IsCompletedSuccessfully &&
               remotePreference.Result.FailureCode == SharpLinkRuntimeConfigurationUpdateFailureCode.UnsupportedByImplementation,
            "an unsupported remote preference reports its typed code without observing the wait token");

        var replacement = client.TryReplaceInterceptors(UnobservedInterceptors<ISharpLinkInterceptor>());
        var nullReplacement = CaptureException(() => client.TryReplaceInterceptors(null!));
        Ensure(replacement.FailureCode == SharpLinkRuntimeConfigurationUpdateFailureCode.UnsupportedByImplementation &&
               nullReplacement is ArgumentNullException,
            "client replacement checks null but does not enumerate for an unsupported implementation");

        Ensure(client is not ISharpLinkClientReconnectControl and not ISharpLinkClientHeartbeatControl and
               not ISharpLinkClientRequestTimeoutControl and not ISharpLinkClientRetryControl and
               not ISharpLinkClientEndpointAdmissionControl and not ISharpLinkClientCircuitBreakerControl,
            "a client can omit each runtime policy control");
        foreach (var getter in new[]
        {
            nameof(ISharpLinkClientReconnectControl.GetReconnectPolicy),
            nameof(ISharpLinkClientHeartbeatControl.GetHeartbeatConfigurationSnapshot),
            nameof(ISharpLinkClientRequestTimeoutControl.GetRequestTimeoutPolicySnapshot),
            nameof(ISharpLinkClientRetryControl.GetRetryPolicySnapshot),
            nameof(ISharpLinkClientEndpointAdmissionControl.GetEndpointAdmissionPolicySnapshot),
            nameof(ISharpLinkClientCircuitBreakerControl.GetCircuitBreakerPolicySnapshot)
        })
            Ensure(typeof(ISharpLinkClient).GetMethod(getter) is null, $"{getter} belongs to its optional control");

        var breaker = client.UpdateCircuitBreaker(new UnobservedBreakerOptions());
        var disableBreaker = client.DisableCircuitBreaker();
        var disableAdmission = client.DisableEndpointAdmissionPolicy();
        var nullBreaker = CaptureException(() => client.UpdateCircuitBreaker(null!));
        var nullAdmission = CaptureException(() => client.UpdateEndpointAdmissionPolicy(null!));
        Ensure(breaker.FailureCode == SharpLinkRuntimeConfigurationUpdateFailureCode.UnsupportedByImplementation &&
               disableBreaker.FailureCode == SharpLinkRuntimeConfigurationUpdateFailureCode.UnsupportedByImplementation &&
               disableAdmission.FailureCode == SharpLinkRuntimeConfigurationUpdateFailureCode.UnsupportedByImplementation &&
               nullBreaker is ArgumentNullException && nullAdmission is ArgumentNullException,
            "optional endpoint groups validate null and never touch unsupported user getters");

        var retry = client.UpdateRetryPolicy(new UnobservedRetryOptions());
        var disableRetry = client.DisableRetry();
        var nullRetry = CaptureException(() => client.UpdateRetryPolicy((ISharpLinkRetryOptions)null!));
        Ensure(retry.FailureCode == SharpLinkRuntimeConfigurationUpdateFailureCode.UnsupportedByImplementation &&
               disableRetry.FailureCode == SharpLinkRuntimeConfigurationUpdateFailureCode.UnsupportedByImplementation &&
               nullRetry is ArgumentNullException,
            "retry opt-out checks null but never evaluates an unsupported implementation's options getters");

        var heartbeat = client.UpdateHeartbeat(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10));
        var interval = client.UpdateHeartbeatInterval(TimeSpan.FromSeconds(5));
        var timeout = client.UpdateHeartbeatTimeout(TimeSpan.FromSeconds(10));
        var invalidHeartbeat = CaptureException(() =>
            client.UpdateHeartbeat(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(5)));
        var invalidInterval = CaptureException(() => client.UpdateHeartbeatInterval(TimeSpan.Zero));
        var invalidTimeoutArgument = CaptureException(() => client.UpdateHeartbeatTimeout(TimeSpan.Zero));
        Ensure(heartbeat.FailureCode == SharpLinkRuntimeConfigurationUpdateFailureCode.UnsupportedByImplementation &&
               interval.FailureCode == SharpLinkRuntimeConfigurationUpdateFailureCode.UnsupportedByImplementation &&
               timeout.FailureCode == SharpLinkRuntimeConfigurationUpdateFailureCode.UnsupportedByImplementation &&
               invalidHeartbeat is ArgumentException &&
               invalidInterval is ArgumentOutOfRangeException && invalidTimeoutArgument is ArgumentOutOfRangeException,
            "heartbeat shape validation precedes capability dispatch without reading a missing snapshot");

        var reconnect = client.UpdateReconnectPolicy(new SharpLinkReconnectPolicy(
            TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(1), 2d, 1d, 1d, TimeSpan.Zero));
        var nullReconnect = CaptureException(() => client.UpdateReconnectPolicy(null!));
        Ensure(reconnect.FailureCode == SharpLinkRuntimeConfigurationUpdateFailureCode.UnsupportedByImplementation &&
               nullReconnect is ArgumentNullException,
            "reconnect validates the policy argument before reporting a custom opt-out");

        var result = client.UpdateRequestTimeout(TimeSpan.FromSeconds(1));
        var disable = client.DisableRequestTimeout();
        var invalidTimeout = CaptureException(() => client.UpdateRequestTimeout(TimeSpan.Zero));
        var compression = client.UpdateRequestCompressionPolicy(new SharpLinkCompressionSendPolicy());
        var invalidCompression = CaptureException(() => client.UpdateRequestCompressionPolicy(
            new SharpLinkCompressionSendPolicy { MinimumSavingsRatio = double.NaN }));
        Ensure(compression.FailureCode == SharpLinkRuntimeConfigurationUpdateFailureCode.UnsupportedByImplementation &&
               invalidCompression is ArgumentOutOfRangeException,
            "request compression validates inputs before reporting a custom opt-out");
        Ensure(disable.FailureCode == SharpLinkRuntimeConfigurationUpdateFailureCode.UnsupportedByImplementation &&
               invalidTimeout is ArgumentOutOfRangeException,
            "request-timeout opt-out returns typed rejection only after common parameter validation");

        Ensure(client is not ISharpLinkTelemetryDetailControl && client is not ISharpLinkRpcSessionFlushControl,
            "a custom client can omit both snapshot capabilities");
        Ensure(typeof(SharpLinkTelemetryDetailExtensions).GetMethod(
                   nameof(ISharpLinkTelemetryDetailControl.GetTelemetryDetailPolicySnapshot), [typeof(ISharpLinkClient)]) is null &&
               typeof(SharpLinkClientRpcSessionFlushExtensions).GetMethod(
                   nameof(ISharpLinkRpcSessionFlushControl.GetRpcSessionFlushPolicySnapshot), [typeof(ISharpLinkClient)]) is null,
            "client policy snapshots should be read through their capabilities only");
        var telemetry = client.UpdateTelemetryDetailPolicy(SharpLinkTelemetryDetailMode.Basic);
        var invalidMode = CaptureException(() => client.UpdateTelemetryDetailPolicy((SharpLinkTelemetryDetailMode)255));
        Ensure(!telemetry.Succeeded &&
               telemetry.FailureCode == SharpLinkRuntimeConfigurationUpdateFailureCode.UnsupportedByImplementation &&
               invalidMode is ArgumentOutOfRangeException,
            "client telemetry validates the mode before reporting an unsupported implementation");

        var flushResult = client.UpdateRpcSessionFlushPolicy(
            4096,
            TimeSpan.FromMilliseconds(5));
        var invalidFlush = CaptureException(() =>
            client.UpdateRpcSessionFlushPolicy(0, TimeSpan.FromMilliseconds(1)));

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
        Ensure(server is not ISharpLinkTypedInterceptorRegistryProvider &&
               server is not ISharpLinkInterceptorReplacementControl,
            "the custom server exposes neither registry edits nor chain replacement");

        var replacement = server.TryReplaceInterceptors(UnobservedInterceptors<ISharpLinkInterceptor>());
        var nullReplacement = CaptureException(() => server.TryReplaceInterceptors(null!));
        Ensure(replacement.FailureCode == SharpLinkRuntimeConfigurationUpdateFailureCode.UnsupportedByImplementation &&
               nullReplacement is ArgumentNullException,
            "server replacement checks null but does not enumerate for an unsupported implementation");

        var result = server.DisableAdmissionControl();
        var admissionConfigureCalls = 0;
        var admissionEnable = server.EnableAdmissionControl(_ => admissionConfigureCalls++);
        var admissionUpdate = server.UpdateAdmissionControl(_ => admissionConfigureCalls++);
        var nullAdmissionConfigure = CaptureException(() => server.UpdateAdmissionControl(null!));
        Ensure(admissionEnable.FailureCode == SharpLinkRuntimeConfigurationUpdateFailureCode.UnsupportedByImplementation &&
               admissionUpdate.FailureCode == SharpLinkRuntimeConfigurationUpdateFailureCode.UnsupportedByImplementation &&
               nullAdmissionConfigure is ArgumentNullException &&
               admissionConfigureCalls == 0, "unsupported business admission validates null but never runs user code");

        var compression = server.UpdateResponseCompressionPolicy(new SharpLinkCompressionSendPolicy());
        var invalidCompression = CaptureException(() => server.UpdateResponseCompressionPolicy(
            new SharpLinkCompressionSendPolicy { MinimumSavingsRatio = double.NaN }));
        Ensure(compression.FailureCode == SharpLinkRuntimeConfigurationUpdateFailureCode.UnsupportedByImplementation &&
               invalidCompression is ArgumentOutOfRangeException,
            "response compression should validate inputs before reporting missing custom support");
        var configured = 0;
        var connectionAdmission = server.UpdateConnectionAdmission(_ => configured++);
        Ensure(connectionAdmission.FailureCode == SharpLinkRuntimeConfigurationUpdateFailureCode.UnsupportedByImplementation &&
               configured == 0, "unsupported connection admission does not execute consumer code");

        var capacity = server.UpdateCallCapacity(1, 1);
        var invalidCapacity = CaptureException(() => server.UpdateCallCapacity(0, 1));
        Ensure(capacity.FailureCode == SharpLinkRuntimeConfigurationUpdateFailureCode.UnsupportedByImplementation &&
               invalidCapacity is ArgumentOutOfRangeException,
            "call capacity validates primitive limits before reporting a custom opt-out");

        Ensure(server is not ISharpLinkTelemetryDetailControl && server is not ISharpLinkRpcSessionFlushControl,
            "a custom server can omit both snapshot capabilities");
        Ensure(typeof(SharpLinkTelemetryDetailExtensions).GetMethod(
                   nameof(ISharpLinkTelemetryDetailControl.GetTelemetryDetailPolicySnapshot), [typeof(ISharpLinkServer)]) is null &&
               typeof(SharpLinkServerRpcSessionFlushExtensions).GetMethod(
                   nameof(ISharpLinkRpcSessionFlushControl.GetRpcSessionFlushPolicySnapshot), [typeof(ISharpLinkServer)]) is null,
            "server policy snapshots should be read through their capabilities only");
        var telemetry = server.UpdateTelemetryDetailPolicy(SharpLinkTelemetryDetailMode.Basic);
        var invalidMode = CaptureException(() => server.UpdateTelemetryDetailPolicy((SharpLinkTelemetryDetailMode)255));
        Ensure(!telemetry.Succeeded &&
               telemetry.FailureCode == SharpLinkRuntimeConfigurationUpdateFailureCode.UnsupportedByImplementation &&
               invalidMode is ArgumentOutOfRangeException,
            "server telemetry validates the mode before reporting an unsupported implementation");

        var flushResult = server.UpdateRpcSessionFlushPolicy(
            4096,
            TimeSpan.FromMilliseconds(5));
        var invalidFlush = CaptureException(() =>
            server.UpdateRpcSessionFlushPolicy(0, TimeSpan.FromMilliseconds(1)));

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

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
