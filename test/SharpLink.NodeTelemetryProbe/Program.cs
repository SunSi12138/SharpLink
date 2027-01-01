using SharpLink;

// This executable starts without TUnit's tracing listeners. Check that
// property before measuring the steady state on the current thread.
if (NodeTelemetry.ActivitySource.HasListeners() || NodeTelemetry.Begin(true, default) != null ||
    NodeTelemetry.Begin(false, default, attempt: true) != null || NodeTelemetry.StartAdmission() != null)
    throw new InvalidOperationException("A telemetry listener is active in the isolated process.");

static void Exercise()
{
    NodeTelemetry.Begin(true, default);
    NodeTelemetry.Begin(false, default);
    NodeTelemetry.Begin(false, default, attempt: true);
    NodeTelemetry.StartAdmission();
    NodeTelemetry.FinishQueue(NodeTelemetry.Queued(), "send");
    NodeTelemetry.Lease(1);
    NodeTelemetry.Lease(-1);
    NodeTelemetry.RetirementOverdue();
    NodeTelemetry.ObserveRetirement(Task.CompletedTask);
}

Exercise();
var start = GC.GetAllocatedBytesForCurrentThread();
for (int i = 0; i < 20_000; ++i) Exercise();
var bytes = GC.GetAllocatedBytesForCurrentThread() - start;
Console.WriteLine($"disabled calls=20000 bytes={bytes}");
return bytes == 0 ? 0 : 1;
