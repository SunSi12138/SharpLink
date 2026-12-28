using SharpLink.Abstractions.Capabilities;

namespace SharpLink.Abstractions;

/// <summary>Controls SharpLink-owned optional telemetry detail without replacing OpenTelemetry infrastructure.</summary>
public enum SharpLinkTelemetryDetailMode : byte
{
    /// <summary>Emits stable baseline RPC telemetry only.</summary>
    Basic = 0,

    /// <summary>Adds SharpLink diagnostic trace detail such as request identity and lifetime-source enrichment.</summary>
    Detailed = 1
}

/// <summary>Describes one atomically published SharpLink telemetry-detail policy generation.</summary>
public readonly record struct SharpLinkTelemetryDetailPolicySnapshot(
    ulong Generation,
    SharpLinkTelemetryDetailMode Mode)
{
    /// <summary>Gets whether optional SharpLink diagnostic trace detail is enabled.</summary>
    public bool Detailed => Mode == SharpLinkTelemetryDetailMode.Detailed;
}

/// <summary>Runtime helpers for replacing SharpLink-owned optional telemetry detail.</summary>
public static class SharpLinkTelemetryDetailExtensions
{
    /// <summary>Gets the currently published Client telemetry-detail generation.</summary>
    public static SharpLinkTelemetryDetailPolicySnapshot GetTelemetryDetailPolicySnapshot(this ISharpLinkClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        return client is ISharpLinkTelemetryDetailControl runtime
            ? runtime.GetTelemetryDetailPolicySnapshot()
            : throw new NotSupportedException("This ISharpLinkClient implementation does not support runtime telemetry-detail policy updates.");
    }

    /// <summary>Publishes the telemetry-detail mode captured by future Client logical calls.</summary>
    public static SharpLinkRuntimeConfigurationUpdateResult UpdateTelemetryDetailPolicy(this ISharpLinkClient client, SharpLinkTelemetryDetailMode mode)
    {
        ArgumentNullException.ThrowIfNull(client);
        return TryPublishTelemetryDetailPolicy(client, mode);
    }

    /// <summary>Gets the currently published Server telemetry-detail generation.</summary>
    public static SharpLinkTelemetryDetailPolicySnapshot GetTelemetryDetailPolicySnapshot(this ISharpLinkServer server)
    {
        ArgumentNullException.ThrowIfNull(server);
        return server is ISharpLinkTelemetryDetailControl runtime
            ? runtime.GetTelemetryDetailPolicySnapshot()
            : throw new NotSupportedException("This ISharpLinkServer implementation does not support runtime telemetry-detail policy updates.");
    }

    /// <summary>Publishes the telemetry-detail mode captured by future Server call dispatches.</summary>
    public static SharpLinkRuntimeConfigurationUpdateResult UpdateTelemetryDetailPolicy(this ISharpLinkServer server, SharpLinkTelemetryDetailMode mode)
    {
        ArgumentNullException.ThrowIfNull(server);
        return TryPublishTelemetryDetailPolicy(server, mode);
    }

    internal static SharpLinkRuntimeConfigurationUpdateResult TryPublishTelemetryDetailPolicy(
        object owner, SharpLinkTelemetryDetailMode mode)
    {
        Validate(mode);
        return owner is ISharpLinkTelemetryDetailControl control
            ? control.UpdateTelemetryDetailPolicy(mode)
            : SharpLinkRuntimeConfigurationUpdateResult.Failure(
                SharpLinkRuntimeConfigurationUpdateFailureCode.UnsupportedByImplementation,
                "This implementation does not expose runtime telemetry detail control.");
    }

    internal static void Validate(SharpLinkTelemetryDetailMode mode)
    {
        if (mode is not SharpLinkTelemetryDetailMode.Basic and not SharpLinkTelemetryDetailMode.Detailed)
            throw new ArgumentOutOfRangeException(nameof(mode));
    }
}

internal sealed class SharpLinkTelemetryDetailGeneration(
    ulong generation,
    SharpLinkTelemetryDetailMode mode)
{
    internal ulong Generation { get; } = generation;
    internal SharpLinkTelemetryDetailMode Mode { get; } = mode;
}
