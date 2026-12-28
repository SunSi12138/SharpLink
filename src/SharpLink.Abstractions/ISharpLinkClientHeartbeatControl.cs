namespace SharpLink.Abstractions.Capabilities;

/// <summary>Optional live control of a client's heartbeat scheduling and liveness timeout.</summary>
public interface ISharpLinkClientHeartbeatControl
{
    /// <summary>Gets the currently published complete heartbeat configuration.</summary>
    SharpLinkHeartbeatConfigurationSnapshot GetHeartbeatConfigurationSnapshot();

    /// <summary>Attempts to publish a complete interval and timeout pair.</summary>
    /// <remarks>
    /// Both values must be positive and the timeout must exceed the interval. Updating the configuration
    /// reschedules existing waits without resetting captured Ping or peer-activity timestamps.
    /// </remarks>
    SharpLinkRuntimeConfigurationUpdateResult UpdateHeartbeat(TimeSpan interval, TimeSpan timeout);

    /// <summary>Attempts to atomically change the interval while retaining the current timeout.</summary>
    SharpLinkRuntimeConfigurationUpdateResult UpdateHeartbeatInterval(TimeSpan interval);

    /// <summary>Attempts to atomically change the timeout while retaining the current interval.</summary>
    SharpLinkRuntimeConfigurationUpdateResult UpdateHeartbeatTimeout(TimeSpan timeout);
}
