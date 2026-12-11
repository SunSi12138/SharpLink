namespace SharpLink.Server;

/// <summary>Optional capability for publishing a server's live business admission policy.</summary>
/// <remarks>
/// Implement independently of connection and handshake admission or active-RPC capacity.
/// Validation and application callback failures remain exceptions. Rejections leave the current
/// publication unchanged. Requests that already captured an enabled generation retain it.
/// </remarks>
public interface ISharpLinkServerAdmissionControl
{
    /// <summary>Attempts to configure and enable a complete admission policy.</summary>
    SharpLinkRuntimeConfigurationUpdateResult TryEnableAdmissionControl(
        Action<SharpLinkAdmissionControlOptions> configure);

    /// <summary>Attempts to replace the enabled admission policy without modifying its source on rejection.</summary>
    SharpLinkRuntimeConfigurationUpdateResult TryUpdateAdmissionControl(
        Action<SharpLinkAdmissionControlOptions> configure);

    /// <summary>Attempts to disable admission for future captures. Already disabled is a success.</summary>
    SharpLinkRuntimeConfigurationUpdateResult TryDisableAdmissionControl();
}
