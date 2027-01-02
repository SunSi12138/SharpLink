using SharpLink.UnitTests.Runtime;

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

    // Only failed cleanup may move a paused clock. Even if advancing it releases
    // the operation, the original wall-clock watchdog must still fail the test.
    private static async Task AwaitTimerCleanupAsync(
        Task operation, ManualTimeProvider? clock, string phase, int watchdogSeconds = 5,
        ManualTimeProvider? otherClock = null)
    {
        if (operation.IsCompletedSuccessfully)
            return;

        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(watchdogSeconds));
        try
        {
            await operation.WaitAsync(guard.Token);
        }
        catch (OperationCanceledException error) when (guard.IsCancellationRequested)
        {
            var timeout = new TimeoutException($"{phase} exceeded its {watchdogSeconds}s cleanup watchdog.", error);
            try
            {
                var recovery = TimeSpan.FromSeconds(watchdogSeconds);
                if (!operation.IsCompleted)
                    clock?.Advance(recovery);
                if (!operation.IsCompleted && !ReferenceEquals(otherClock, clock))
                    otherClock?.Advance(recovery);
                await operation.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception cleanupError)
            {
                // A genuine hang is a second failure. Report it now and keep
                // observing the original operation if it subsequently faults.
                ObserveLateTimerFailure(operation);
                throw new AggregateException($"{phase} failed during bounded recovery ({operation.Status}).",
                    timeout, cleanupError);
            }
            throw timeout;
        }
    }

    private static void ObserveLateTimerFailure(Task operation)
        => _ = operation.ContinueWith(static task => Console.Error.WriteLine(task.Exception),
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted |
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

    private static async ValueTask<SharpLinkAssemblyUnregisterResult> AwaitTimerUnregisterAsync(
        ValueTask<SharpLinkAssemblyUnregisterResult> unregister, ManualTimeProvider? clock)
    {
        if (clock is null || unregister.IsCompleted)
            return await unregister;

        var operation = unregister.AsTask();
        await AwaitTimerCleanupAsync(operation, clock, "Assembly unregister");
        return await operation;
    }
}
