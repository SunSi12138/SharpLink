namespace SharpLink.Abstractions.Capabilities;

/// <summary>Optional live telemetry detail updates for a SharpLink client or server.</summary>
public interface ISharpLinkTelemetryDetailControl
{
    /// <summary>Gets the currently published telemetry detail generation.</summary>
    SharpLinkTelemetryDetailPolicySnapshot GetTelemetryDetailPolicySnapshot();

    /// <summary>Attempts to atomically publish the telemetry detail mode for future calls.</summary>
    /// <remarks>An invalid mode remains an argument exception; expected runtime rejections are typed results.</remarks>
    SharpLinkRuntimeConfigurationUpdateResult UpdateTelemetryDetailPolicy(SharpLinkTelemetryDetailMode mode);
}
