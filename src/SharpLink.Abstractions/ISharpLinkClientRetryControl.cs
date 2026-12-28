namespace SharpLink.Abstractions.Capabilities;

/// <summary>Optional live control of a client's logical RPC retry policy.</summary>
/// <remarks>
/// Successful changes apply to future eligible invocations and do not reconfigure in-flight retry loops.
/// </remarks>
public interface ISharpLinkClientRetryControl
{
    /// <summary>Gets the currently published retry-policy generation.</summary>
    SharpLinkRetryPolicySnapshot GetRetryPolicySnapshot();

    /// <summary>Attempts to publish the bounded built-in retry policy.</summary>
    SharpLinkRuntimeConfigurationUpdateResult UpdateRetryPolicy(ISharpLinkRetryOptions options);

    /// <summary>Attempts to publish a custom retry policy with the default attempt limits.</summary>
    SharpLinkRuntimeConfigurationUpdateResult UpdateRetryPolicy(ISharpLinkRetryPolicy policy);

    /// <summary>Attempts to publish a custom retry policy with explicit bounded limits.</summary>
    SharpLinkRuntimeConfigurationUpdateResult UpdateRetryPolicy(ISharpLinkRetryPolicy policy, ISharpLinkRetryOptions limits);

    /// <summary>Attempts to disable retries for future eligible logical RPCs.</summary>
    SharpLinkRuntimeConfigurationUpdateResult DisableRetry();
}
