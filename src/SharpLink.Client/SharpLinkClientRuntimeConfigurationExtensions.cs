namespace SharpLink.Client;

/// <summary>Non-throwing expected-rejection paths for Client runtime configuration publication.</summary>
/// <remarks>
/// These methods return a structured result for lifecycle and mode rejections. Invalid arguments,
/// cancellation, generation exhaustion, internal invariant failures, and fatal runtime failures remain exceptions.
/// </remarks>
public static class SharpLinkClientRuntimeConfigurationExtensions
{
    /// <summary>Attempts to replace the entire interceptor chain with Around interceptors.</summary>
    /// <remarks>
    /// On built-in endpoints this also removes request, response and per-message registrations.
    /// To change one interceptor while preserving the other stages, edit the typed registry by ID.
    /// </remarks>
    public static SharpLinkRuntimeConfigurationUpdateResult TryReplaceInterceptors(
        this ISharpLinkClient client,
        IEnumerable<ISharpLinkInterceptor> interceptors)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(interceptors);
        return client is ISharpLinkInterceptorReplacementControl runtime
            ? runtime.TryReplaceInterceptors(interceptors)
            : Unsupported(nameof(TryReplaceInterceptors));
    }

    /// <summary>Attempts to publish a custom request timeout.</summary>
    public static SharpLinkRuntimeConfigurationUpdateResult UpdateRequestTimeout(
        this ISharpLinkClient client,
        TimeSpan timeout)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);
        return client is ISharpLinkClientRequestTimeoutControl runtime
            ? runtime.UpdateRequestTimeout(timeout)
            : Unsupported(nameof(UpdateRequestTimeout));
    }

    /// <summary>Attempts to disable the published request-timeout policy.</summary>
    public static SharpLinkRuntimeConfigurationUpdateResult DisableRequestTimeout(this ISharpLinkClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        return client is ISharpLinkClientRequestTimeoutControl runtime
            ? runtime.DisableRequestTimeout()
            : Unsupported(nameof(DisableRequestTimeout));
    }

    /// <summary>Attempts to publish the built-in retry policy using a copy of the supplied options.</summary>
    public static SharpLinkRuntimeConfigurationUpdateResult UpdateRetry(
        this ISharpLinkClient client,
        ISharpLinkRetryOptions options)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(options);
        return client is ISharpLinkClientRetryControl runtime
            ? runtime.UpdateRetry(SharpLinkClient.ClientRetrySettings.CopyValidated(options))
            : Unsupported(nameof(UpdateRetry));
    }

    /// <summary>Attempts to publish a custom retry policy with the default limit of three attempts.</summary>
    public static SharpLinkRuntimeConfigurationUpdateResult UpdateRetryPolicy(
        this ISharpLinkClient client,
        ISharpLinkRetryPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(policy);
        return client is ISharpLinkClientRetryControl runtime
            ? runtime.UpdateRetryPolicy(policy)
            : Unsupported(nameof(UpdateRetryPolicy));
    }

    /// <summary>Attempts to publish a custom retry policy with an explicit attempt limit.</summary>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="client"/>, <paramref name="policy"/> or <paramref name="limits"/> is null.
    /// </exception>
    public static SharpLinkRuntimeConfigurationUpdateResult UpdateRetryPolicy(
        this ISharpLinkClient client,
        ISharpLinkRetryPolicy policy,
        ISharpLinkRetryOptions limits)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(limits);
        return client is ISharpLinkClientRetryControl runtime
            ? runtime.UpdateRetryPolicy(policy, SharpLinkClient.ClientRetrySettings.CopyValidated(limits))
            : Unsupported(nameof(UpdateRetryPolicy));
    }

    /// <summary>Attempts to disable retry publication.</summary>
    public static SharpLinkRuntimeConfigurationUpdateResult DisableRetry(this ISharpLinkClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        return client is ISharpLinkClientRetryControl runtime
            ? runtime.DisableRetry()
            : Unsupported(nameof(DisableRetry));
    }

    /// <summary>Attempts to publish the complete heartbeat configuration.</summary>
    public static SharpLinkRuntimeConfigurationUpdateResult UpdateHeartbeat(
        this ISharpLinkClient client,
        TimeSpan interval,
        TimeSpan timeout)
    {
        ArgumentNullException.ThrowIfNull(client);
        SharpLinkClient.ValidateHeartbeatConfiguration(interval, timeout);
        return client is ISharpLinkClientHeartbeatControl runtime
            ? runtime.UpdateHeartbeat(interval, timeout)
            : Unsupported(nameof(UpdateHeartbeat));
    }

    /// <summary>Attempts to publish a new heartbeat interval while retaining the current timeout.</summary>
    public static SharpLinkRuntimeConfigurationUpdateResult UpdateHeartbeatInterval(
        this ISharpLinkClient client,
        TimeSpan interval)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(interval, TimeSpan.Zero);
        return client is ISharpLinkClientHeartbeatControl runtime
            ? runtime.UpdateHeartbeatInterval(interval)
            : Unsupported(nameof(UpdateHeartbeatInterval));
    }

    /// <summary>Attempts to publish a new heartbeat timeout while retaining the current interval.</summary>
    public static SharpLinkRuntimeConfigurationUpdateResult UpdateHeartbeatTimeout(
        this ISharpLinkClient client,
        TimeSpan timeout)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);
        return client is ISharpLinkClientHeartbeatControl runtime
            ? runtime.UpdateHeartbeatTimeout(timeout)
            : Unsupported(nameof(UpdateHeartbeatTimeout));
    }

    /// <summary>Attempts to publish the reconnect policy.</summary>
    public static SharpLinkRuntimeConfigurationUpdateResult UpdateReconnectPolicy(
        this ISharpLinkClient client,
        SharpLinkReconnectPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(policy);
        return client is ISharpLinkClientReconnectControl runtime
            ? runtime.UpdateReconnectPolicy(policy)
            : Unsupported(nameof(UpdateReconnectPolicy));
    }

    /// <summary>Attempts to publish a custom endpoint-admission policy.</summary>
    public static SharpLinkRuntimeConfigurationUpdateResult UpdateEndpointAdmissionPolicy(
        this ISharpLinkClient client,
        ISharpLinkEndpointAdmissionPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(policy);
        return client is ISharpLinkClientEndpointAdmissionControl runtime
            ? runtime.UpdateEndpointAdmissionPolicy(policy)
            : Unsupported(nameof(UpdateEndpointAdmissionPolicy));
    }

    /// <summary>Attempts to disable custom endpoint admission.</summary>
    public static SharpLinkRuntimeConfigurationUpdateResult DisableEndpointAdmissionPolicy(this ISharpLinkClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        return client is ISharpLinkClientEndpointAdmissionControl runtime
            ? runtime.DisableEndpointAdmissionPolicy()
            : Unsupported(nameof(DisableEndpointAdmissionPolicy));
    }

    /// <summary>Attempts to publish the endpoint circuit-breaker configuration.</summary>
    public static SharpLinkRuntimeConfigurationUpdateResult UpdateCircuitBreaker(
        this ISharpLinkClient client,
        ISharpLinkCircuitBreakerOptions options)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(options);
        return client is ISharpLinkClientCircuitBreakerControl runtime
            ? runtime.UpdateCircuitBreaker(SharpLinkCircuitBreakerOptions.CaptureValidated(options))
            : Unsupported(nameof(UpdateCircuitBreaker));
    }

    /// <summary>Attempts to disable the endpoint circuit breaker.</summary>
    public static SharpLinkRuntimeConfigurationUpdateResult DisableCircuitBreaker(this ISharpLinkClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        return client is ISharpLinkClientCircuitBreakerControl runtime
            ? runtime.DisableCircuitBreaker()
            : Unsupported(nameof(DisableCircuitBreaker));
    }

    /// <summary>Attempts to publish the request-compression send policy.</summary>
    public static SharpLinkRuntimeConfigurationUpdateResult UpdateRequestCompressionPolicy(
        this ISharpLinkClient client,
        SharpLinkCompressionSendPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(client);
        CompressionSendPolicySnapshot.Validate(policy);
        return client is ISharpLinkClientRequestCompressionControl runtime
            ? runtime.UpdateRequestCompressionPolicy(policy)
            : Unsupported(nameof(UpdateRequestCompressionPolicy));
    }

    /// <summary>Attempts to publish and reconcile the response-compression preference.</summary>
    public static ValueTask<SharpLinkRuntimeConfigurationUpdateResult> SetResponseCompressionPreferenceAsync(
        this ISharpLinkClient client,
        bool allowResponseCompression,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        return client is ISharpLinkClientResponseCompressionPreferenceControl runtime
            ? runtime.SetResponseCompressionPreferenceAsync(allowResponseCompression, cancellationToken)
            : ValueTask.FromResult(Unsupported(nameof(SetResponseCompressionPreferenceAsync)));
    }

    private static SharpLinkRuntimeConfigurationUpdateResult Unsupported(string operation)
        => SharpLinkRuntimeConfigurationUpdateResult.Failure(
            SharpLinkRuntimeConfigurationUpdateFailureCode.UnsupportedByImplementation,
            $"This ISharpLinkClient implementation does not expose the structured runtime configuration operation '{operation}'.");
}
