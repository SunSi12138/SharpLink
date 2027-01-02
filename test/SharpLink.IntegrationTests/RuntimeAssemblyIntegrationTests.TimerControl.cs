namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    // Replay the original wall-clock paths separately. The serial suite
    // also probes the boundaries under a controllable monotonic clock.
    private static bool UseRealTimerControl => Environment.GetEnvironmentVariable("SHARPLINK_TEST_REAL_TIMERS") switch
    {
        null or "" or "0" => false,
        "1" => true,
        _ => throw new InvalidOperationException("Unexpected timer control mode.")
    };

    private static void RecordTimerControl(TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(clock);
        var system = ReferenceEquals(clock, TimeProvider.System);
        if (system != UseRealTimerControl)
            throw new InvalidOperationException("Unexpected RPC timing source.");
        Console.WriteLine(system ? "RPC_TIMER_V1 System" : "RPC_TIMER_V1 Controlled");
    }
}
