using System;
using System.Diagnostics.Tracing;
using System.Runtime.CompilerServices;

namespace SharpLink.Benchmarks;

[EventSource(Name = "SharpLink-R8-ResidualAllocation")]
internal sealed class ResidualTraceBoundary : EventSource
{
    internal static readonly bool Requested =
        Environment.GetEnvironmentVariable("SHARPLINK_R8_RESIDUAL_TRACE") == "1";
    private static readonly ResidualTraceBoundary Log = new();

    [Event(1)]
    public void Boundary(int index, int stage, int operations, long bytes)
        => WriteEvent(1, index, stage, operations, bytes);

    // Never emit inside the original raw GC-counter interval.
    internal static void Mark(int index, int stage, int operations, long bytes)
    {
        if (Requested)
            Log.Boundary(index, stage, operations, bytes);
    }

    internal static void Calibrate()
    {
        if (!Requested) return;
        Mark(-1, 0, 1, 0);
        var before = GC.GetTotalAllocatedBytes(precise: true);
        GC.KeepAlive(AllocateTraceControl());
        var bytes = GC.GetTotalAllocatedBytes(precise: true) - before;
        Mark(-1, 1, 1, bytes);
        if (bytes < 262144)
            throw new InvalidOperationException("trace calibration allocation invisible");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static byte[] AllocateTraceControl() => new byte[262144];
}
