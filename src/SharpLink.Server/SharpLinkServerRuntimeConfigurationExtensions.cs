namespace SharpLink.Server;

/// <summary>Non-throwing expected-rejection paths for Server runtime configuration publication.</summary>
/// <remarks>
/// Lifecycle, mode, and publication conflicts are returned as structured results. Invalid arguments,
/// application callbacks, cancellation, internal invariants, and fatal runtime failures remain exceptions.
/// </remarks>
public static class SharpLinkServerRuntimeConfigurationExtensions
{
    /// <summary>Attempts to replace the entire interceptor chain with Around interceptors.</summary>
    /// <remarks>
    /// On built-in endpoints this also removes request, response and per-message registrations.
    /// To change one interceptor while preserving the other stages, edit the typed registry by ID.
    /// </remarks>
    public static SharpLinkRuntimeConfigurationUpdateResult TryReplaceInterceptors(
        this ISharpLinkServer server,
        IEnumerable<ISharpLinkInterceptor> interceptors)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(interceptors);
        return server is ISharpLinkInterceptorReplacementControl runtime
            ? runtime.TryReplaceInterceptors(interceptors)
            : Unsupported(nameof(TryReplaceInterceptors));
    }

    /// <summary>Attempts to publish the response-compression send policy.</summary>
    public static SharpLinkRuntimeConfigurationUpdateResult UpdateResponseCompressionPolicy(
        this ISharpLinkServer server,
        SharpLinkCompressionSendPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(server);
        CompressionSendPolicySnapshot.Validate(policy);
        return server is ISharpLinkServerResponseCompressionControl runtime
            ? runtime.UpdateResponseCompressionPolicy(policy)
            : Unsupported(nameof(UpdateResponseCompressionPolicy));
    }

    /// <summary>Attempts to publish server call-capacity limits.</summary>
    public static SharpLinkRuntimeConfigurationUpdateResult UpdateCallCapacity(
        this ISharpLinkServer server,
        int maxConcurrentCallsPerConnection,
        int maxConcurrentCallsPerServer)
    {
        ArgumentNullException.ThrowIfNull(server);
        ServerCallCapacityLimits.Validate(maxConcurrentCallsPerConnection, maxConcurrentCallsPerServer);
        return server is ISharpLinkServerCallCapacityControl runtime
            ? runtime.UpdateCallCapacity(maxConcurrentCallsPerConnection, maxConcurrentCallsPerServer)
            : Unsupported(nameof(UpdateCallCapacity));
    }

    /// <summary>Attempts to publish pre-session connection-admission targets.</summary>
    public static SharpLinkRuntimeConfigurationUpdateResult UpdateConnectionAdmission(
        this ISharpLinkServer server,
        Action<SharpLinkConnectionAdmissionOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(configure);
        if (server is not ISharpLinkServerConnectionAdmissionControl runtime)
            return Unsupported(nameof(UpdateConnectionAdmission));

        var options = new SharpLinkConnectionAdmissionOptions();
        configure(options);
        var candidate = options.CloneValidated();
        return runtime.UpdateConnectionAdmission(
            candidate.MaxConcurrentConnections, candidate.MaxConcurrentHandshakes);
    }

    /// <summary>Attempts to enable admission control.</summary>
    public static SharpLinkRuntimeConfigurationUpdateResult EnableAdmissionControl(
        this ISharpLinkServer server,
        Action<SharpLinkAdmissionControlOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(configure);
        return server is ISharpLinkServerAdmissionControl runtime
            ? runtime.EnableAdmissionControl(configure)
            : Unsupported(nameof(EnableAdmissionControl));
    }

    /// <summary>Attempts to replace the enabled admission-control generation.</summary>
    public static SharpLinkRuntimeConfigurationUpdateResult UpdateAdmissionControl(
        this ISharpLinkServer server,
        Action<SharpLinkAdmissionControlOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(configure);
        return server is ISharpLinkServerAdmissionControl runtime
            ? runtime.UpdateAdmissionControl(configure)
            : Unsupported(nameof(UpdateAdmissionControl));
    }

    /// <summary>Attempts to disable admission control.</summary>
    public static SharpLinkRuntimeConfigurationUpdateResult DisableAdmissionControl(this ISharpLinkServer server)
    {
        ArgumentNullException.ThrowIfNull(server);
        return server is ISharpLinkServerAdmissionControl runtime
            ? runtime.DisableAdmissionControl()
            : Unsupported(nameof(DisableAdmissionControl));
    }

    /// <summary>
    /// Attempts to publish the immutable desired configuration captured by future sessions and,
    /// when requested, waits for the server-owned rolling-refresh scan.
    /// </summary>
    /// <remarks>
    /// Lifecycle closure and unsupported custom implementations are structured outcomes. Invalid
    /// configuration, caller cancellation, generation exhaustion, and internal invariants remain exceptions.
    /// A pre-cancelled token cancels the wait after common argument validation and before capability lookup.
    /// Later cancellation stops only this wait. A server-owned rollout already in progress continues.
    /// </remarks>
    public static ValueTask<SharpLinkServerDesiredSessionPublicationResult> TryPublishDesiredSessionAsync(
        this ISharpLinkServer server,
        SharpLinkServerDesiredSessionConfiguration configuration,
        SharpLinkSessionRolloutMode rolloutMode = SharpLinkSessionRolloutMode.FutureOnly,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        if (rolloutMode is not SharpLinkSessionRolloutMode.FutureOnly and
            not SharpLinkSessionRolloutMode.RollingRefresh)
        {
            throw new ArgumentOutOfRangeException(nameof(rolloutMode));
        }
        if (configuration.MaxFramePayloadBytes is < SharpLinkProtocolOptions.MinMaxFramePayloadBytes or
            > SharpLinkProtocolOptions.MaxMaxFramePayloadBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(configuration));
        }

        ArgumentNullException.ThrowIfNull(server);
        if (cancellationToken.IsCancellationRequested)
            return ValueTask.FromCanceled<SharpLinkServerDesiredSessionPublicationResult>(cancellationToken);

        return server is ISharpLinkServerDesiredSessionControl runtime
            ? runtime.TryPublishDesiredSessionAsync(configuration, rolloutMode, cancellationToken)
            : ValueTask.FromResult(SharpLinkServerDesiredSessionPublicationResult.Failure(
                SharpLinkRuntimeConfigurationUpdateFailureCode.UnsupportedByImplementation,
                "This ISharpLinkServer implementation does not expose structured desired-session publication."));
    }

    private static SharpLinkRuntimeConfigurationUpdateResult Unsupported(string operation)
        => SharpLinkRuntimeConfigurationUpdateResult.Failure(
            SharpLinkRuntimeConfigurationUpdateFailureCode.UnsupportedByImplementation,
            $"This ISharpLinkServer implementation does not expose the structured runtime configuration operation '{operation}'.");
}
