using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    private static readonly TimeSpan NStudyApprovalWindow = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan NStudyEnrollmentWindow = TimeSpan.FromMilliseconds(500);

    private static void ConfigureNStudyClientClock(SharpLinkClientBuilder builder)
    {
        if (!UseRealTimerControl)
            builder.UseTimeProvider(new ManualTimeProvider());
    }

    private static void ConfigureNStudyServerClock(SharpLinkServerBuilder builder)
    {
        if (!UseRealTimerControl)
            builder.UseTimeProvider(new ManualTimeProvider());
    }

    private static ManualTimeProvider? NStudyTimerClock(RpcSession session)
    {
        var clock = session.RuntimeContext.TimeProvider;
        RecordTimerControl(clock);
        return UseRealTimerControl ? null : (ManualTimeProvider)clock;
    }

    private static async Task AdvanceNStudyTimerAsync(ManualTimeProvider? clock, TimeSpan window, CancellationToken ct)
    {
        if (clock is null)
            return;

        // The application can enter its callback before WaitAsync installs its timer.
        // Require the full deadline on the endpoint that owns the blocked operation.
        var due = clock.GetTimestamp() + window.Ticks;
        await WaitForNStudyAsync(() => clock.HasActiveTimerAt(due), ct);
        var tick = TimeSpan.FromTicks(1);
        clock.Advance(window - tick);
        Ensure(clock.HasActiveTimerAt(due), "the endpoint keeps its original timer through the last tick");
        clock.Advance(tick);
    }
}
