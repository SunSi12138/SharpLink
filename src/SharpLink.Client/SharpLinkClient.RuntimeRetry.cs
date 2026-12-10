namespace SharpLink.Client;

internal sealed partial class SharpLinkClient : ISharpLinkClientRetryControl
{
    private ClientRetryGeneration? _retryGeneration;

    public SharpLinkRetryPolicySnapshot GetRetryPolicySnapshot()
    {
        var current = CaptureRetryGeneration();
        return current.Kind == SharpLinkRetryPolicyKind.Disabled
            ? new SharpLinkRetryPolicySnapshot(
                current.Generation,
                SharpLinkRetryPolicyKind.Disabled,
                0,
                TimeSpan.Zero,
                TimeSpan.Zero,
                0)
            : new SharpLinkRetryPolicySnapshot(
                current.Generation,
                current.Kind,
                current.Settings.MaxAttempts,
                current.Settings.InitialBackoff,
                current.Settings.MaxBackoff,
                current.Settings.JitterRatio);
    }

    public void UpdateRetryPolicy(ISharpLinkRetryOptions options)
        => ThrowIfRetryPublicationRejected(TryUpdateRetryPolicyCore(options));

    public void UpdateRetryPolicy(ISharpLinkRetryPolicy policy)
        => ThrowIfRetryPublicationRejected(TryUpdateRetryPolicyCore(policy));

    public void UpdateRetryPolicy(ISharpLinkRetryPolicy policy, ISharpLinkRetryOptions limits)
        => ThrowIfRetryPublicationRejected(TryUpdateRetryPolicyCore(policy, limits));

    public void DisableRetry()
        => ThrowIfRetryPublicationRejected(TryDisableRetryCore());

    SharpLinkRuntimeConfigurationUpdateResult ISharpLinkClientRetryControl.TryUpdateRetryPolicy(ISharpLinkRetryOptions options)
        => TryUpdateRetryPolicyCore(options);

    SharpLinkRuntimeConfigurationUpdateResult ISharpLinkClientRetryControl.TryUpdateRetryPolicy(ISharpLinkRetryPolicy policy)
        => TryUpdateRetryPolicyCore(policy);

    SharpLinkRuntimeConfigurationUpdateResult ISharpLinkClientRetryControl.TryUpdateRetryPolicy(
        ISharpLinkRetryPolicy policy,
        ISharpLinkRetryOptions limits)
        => TryUpdateRetryPolicyCore(policy, limits);

    SharpLinkRuntimeConfigurationUpdateResult ISharpLinkClientRetryControl.TryDisableRetry()
        => TryDisableRetryCore();

    private static void ThrowIfRetryPublicationRejected(SharpLinkRuntimeConfigurationUpdateResult result)
    {
        if (!result.Succeeded)
            throw new InvalidOperationException(result.Message ?? "Retry policy publication was rejected.");
    }

    private ClientRetryGeneration CaptureRetryGeneration()
    {
        var current = Volatile.Read(ref _retryGeneration);
        if (current is not null)
            return current;

        var initial = _retryOptions is null
            ? new ClientRetryGeneration(
                0,
                SharpLinkRetryPolicyKind.Disabled,
                default,
                policy: null)
            : new ClientRetryGeneration(
                0,
                _retryPolicy is null
                    ? SharpLinkRetryPolicyKind.BuiltIn
                    : SharpLinkRetryPolicyKind.Custom,
                ClientRetrySettings.CopyValidated(_retryOptions),
                _retryPolicy);
        return Interlocked.CompareExchange(ref _retryGeneration, initial, null) ?? initial;
    }

    private ResolvedCallControl CaptureRetryGenerationForInvocation(
        RpcMethodDescriptor method,
        in ResolvedCallControl control)
    {
        if (method.Kind != RpcMethodKind.Unary || !method.IsIdempotent)
            return control;

        // The captured retry generation lives on the control only. Any participant that re-enters
        // the terminal invocation copies the control, so the retry policy of one logical call can
        // never be re-captured mid-flight.
        return control with { RetryGeneration = CaptureRetryGeneration() };
    }

    internal readonly record struct ClientRetrySettings(
        int MaxAttempts,
        TimeSpan InitialBackoff,
        TimeSpan MaxBackoff,
        double JitterRatio) : ISharpLinkRetryOptions
    {
        internal static ClientRetrySettings Default { get; } = new(
            3,
            TimeSpan.FromMilliseconds(50),
            TimeSpan.FromMilliseconds(200),
            0.2);

        internal static ClientRetrySettings CopyValidated(ISharpLinkRetryOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);

            var maxAttempts = options.MaxAttempts;
            var initialBackoff = options.InitialBackoff;
            var maxBackoff = options.MaxBackoff;
            var jitterRatio = options.JitterRatio;

            if (maxAttempts is < 1 or > 10)
                throw new ArgumentOutOfRangeException(nameof(options), "MaxAttempts must be from one through ten.");
            if (initialBackoff < TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(options), "InitialBackoff must be non-negative.");
            if (maxBackoff < TimeSpan.Zero || maxBackoff < initialBackoff)
                throw new ArgumentOutOfRangeException(nameof(options), "MaxBackoff must be non-negative and not smaller than InitialBackoff.");
            if (jitterRatio is < 0 or > 1 || double.IsNaN(jitterRatio))
                throw new ArgumentOutOfRangeException(nameof(options), "JitterRatio must be from zero through one.");

            return new ClientRetrySettings(
                maxAttempts,
                initialBackoff,
                maxBackoff,
                jitterRatio);
        }
    }

    internal sealed class ClientRetryGeneration
    {
        internal ClientRetryGeneration(
            ulong generation,
            SharpLinkRetryPolicyKind kind,
            ClientRetrySettings settings,
            ISharpLinkRetryPolicy? policy)
        {
            Generation = generation;
            Kind = kind;
            Settings = settings;
            Policy = policy;
        }

        internal ulong Generation { get; }
        internal SharpLinkRetryPolicyKind Kind { get; }
        internal ClientRetrySettings Settings { get; }
        internal ISharpLinkRetryPolicy? Policy { get; }
        internal bool Enabled => Kind != SharpLinkRetryPolicyKind.Disabled;
    }
}
