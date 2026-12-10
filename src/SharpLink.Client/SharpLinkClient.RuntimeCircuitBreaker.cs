namespace SharpLink.Client;

internal sealed partial class SharpLinkClient : ISharpLinkClientCircuitBreakerControl
{
    public SharpLinkCircuitBreakerPolicySnapshot GetCircuitBreakerPolicySnapshot()
    {
        lock (_stateGate)
        {
            if (_endpointAdmissionPolicy is not SharpLinkCircuitBreaker breaker)
            {
                return new SharpLinkCircuitBreakerPolicySnapshot(
                    _endpointAdmissionPolicyGeneration,
                    Enabled: false,
                    MinimumThroughput: 0,
                    FailureRatio: 0,
                    SamplingDuration: TimeSpan.Zero,
                    BreakDuration: TimeSpan.Zero,
                    HalfOpenMaxCalls: 0);
            }

            var configuration = breaker.CaptureConfiguration();
            return new SharpLinkCircuitBreakerPolicySnapshot(
                _endpointAdmissionPolicyGeneration,
                Enabled: true,
                configuration.MinimumThroughput,
                configuration.FailureRatio,
                configuration.SamplingDuration,
                configuration.BreakDuration,
                configuration.HalfOpenMaxCalls);
        }
    }

    public void UpdateCircuitBreaker(ISharpLinkCircuitBreakerOptions options)
        => ThrowIfEndpointAdmissionPublicationRejected(TryUpdateCircuitBreakerCore(options));

    public void DisableCircuitBreaker()
        => ThrowIfEndpointAdmissionPublicationRejected(TryDisableCircuitBreakerCore());

    SharpLinkRuntimeConfigurationUpdateResult ISharpLinkClientCircuitBreakerControl.TryUpdateCircuitBreaker(
        ISharpLinkCircuitBreakerOptions options)
        => TryUpdateCircuitBreakerCore(options);

    SharpLinkRuntimeConfigurationUpdateResult ISharpLinkClientCircuitBreakerControl.TryDisableCircuitBreaker()
        => TryDisableCircuitBreakerCore();

    private void EnsureEndpointAdmissionGenerationAvailable()
    {
        if (_endpointAdmissionPolicyGeneration == ulong.MaxValue)
            throw new InvalidOperationException("The endpoint admission policy generation is exhausted.");
    }

    private static bool Matches(
        SharpLinkCircuitBreaker.CircuitBreakerConfiguration configuration,
        SharpLinkCircuitBreakerOptions options)
        => configuration.MinimumThroughput == options.MinimumThroughput &&
           configuration.FailureRatio == options.FailureRatio &&
           configuration.SamplingDuration == options.SamplingDuration &&
           configuration.BreakDuration == options.BreakDuration &&
           configuration.HalfOpenMaxCalls == options.HalfOpenMaxCalls;
}
