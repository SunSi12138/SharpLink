namespace SharpLink.Abstractions.Capabilities;

/// <summary>Optional live control of the client-wide request-timeout fallback.</summary>
/// <remarks>Updates apply to future logical calls and do not alter a captured deadline, a method timeout,
/// or an inherited deadline.</remarks>
public interface ISharpLinkClientRequestTimeoutControl
{
    /// <summary>Gets the currently published request-timeout policy generation.</summary>
    SharpLinkRequestTimeoutPolicySnapshot GetRequestTimeoutPolicySnapshot();

    /// <summary>Attempts to publish a positive custom fallback timeout, reporting expected rejection without publication.</summary>
    SharpLinkRuntimeConfigurationUpdateResult UpdateRequestTimeout(TimeSpan timeout);

    /// <summary>Attempts to disable the client-wide fallback for future logical calls.</summary>
    SharpLinkRuntimeConfigurationUpdateResult DisableRequestTimeout();
}
