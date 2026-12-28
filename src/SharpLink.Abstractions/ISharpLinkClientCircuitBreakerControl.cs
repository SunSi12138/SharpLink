namespace SharpLink.Abstractions.Capabilities;

/// <summary>Optional live control of a client-owned endpoint circuit breaker.</summary>
public interface ISharpLinkClientCircuitBreakerControl
{
    /// <summary>Gets the published circuit-breaker configuration and generation.</summary>
    SharpLinkCircuitBreakerPolicySnapshot GetCircuitBreakerPolicySnapshot();

    /// <summary>Attempts to publish a complete circuit-breaker configuration.</summary>
    SharpLinkRuntimeConfigurationUpdateResult UpdateCircuitBreaker(ISharpLinkCircuitBreakerOptions options);

    /// <summary>Attempts to disable the circuit breaker without altering a custom policy.</summary>
    SharpLinkRuntimeConfigurationUpdateResult DisableCircuitBreaker();
}
