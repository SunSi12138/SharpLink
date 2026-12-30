using System.Text.Json.Serialization;
using SharpLink.Runtime;

namespace SharpLink.Transport.Quic.Tests;

internal sealed record ProbeInitial(int? MaxConcurrentInitialConnections, int[]? ReadyBeforeDial,
    long ConnectStarted, long ConnectedAt, long PreparedAt, long FirstCallFinished,
    long MeasuredStarted, long MeasuredFinished)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ProbeBatching? Batching { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public QuicClientTransportFactory.Opening?[]? Openings { get; init; }
}

// Keep the built-in profiles' queue-drain behavior. An explicit UseRpcSessionFlush call
// would introduce a timer even if the size threshold matched the requested profile.
internal sealed record ProbeBatching(string Profile, SharpLinkRpcSessionFlushPolicySnapshot Flush,
    SharpLinkSupportConfigurationSnapshot Configuration)
{
    private const int QueueBytes = 8 * 1024 * 1024;

    internal static SharpLinkPerformanceProfile Parse(string value) => value switch
    {
        "balanced" => SharpLinkPerformanceProfile.Balanced,
        "throughput" => SharpLinkPerformanceProfile.Throughput,
        _ => throw new ArgumentException("Unknown QUIC batching profile.")
    };

    internal static void Configure(SharpLinkClientBuilder builder, SharpLinkPerformanceProfile profile)
        => builder.UseRuntime(options =>
        {
            options.PerformanceProfile = profile;
            options.FlowControl.MaxSendQueueBytes = QueueBytes;
        });

    internal static ProbeBatching Capture(ISharpLinkClient client, SharpLinkPerformanceProfile expected)
    {
        var snapshot = client.GetDiagnosticSnapshot();
        if (client is not ISharpLinkRpcSessionFlushControl control)
            throw new NotSupportedException("The batching probe requires session flush policy snapshots.");
        var flush = control.GetRpcSessionFlushPolicySnapshot();
        var threshold = expected == SharpLinkPerformanceProfile.Balanced ? 16 * 1024 : 64 * 1024;
        if (snapshot.Runtime.PerformanceProfile != expected ||
            snapshot.Configuration.MaxSendQueueBytes != QueueBytes ||
            flush != new SharpLinkRpcSessionFlushPolicySnapshot(0, threshold, TimeSpan.Zero))
            throw new InvalidDataException("Unexpected runtime batching policy.");
        return new ProbeBatching(snapshot.Runtime.PerformanceProfile.ToString(), flush, snapshot.Configuration);
    }
}
