using System.Diagnostics;

namespace SharpLink.Transport.Quic.Tests;

internal readonly record struct ProbeCpu(double UserMs, double SystemMs, double ElapsedMs,
    long AllocatedBytes, ProbeQuicCounters? Quic)
{
    // Process-wide times include transport workers outside the managed thread pool.
    internal readonly record struct StartPoint(TimeSpan User, TimeSpan System, long Timestamp,
        long Allocated, ProbeQuicCounters? Quic)
    {
        internal ProbeCpu Finish(long? finished = null)
        {
            var elapsed = Stopwatch.GetElapsedTime(Timestamp, finished ?? Stopwatch.GetTimestamp());
            var allocated = GC.GetTotalAllocatedBytes(precise: true) - Allocated;
            using var process = Process.GetCurrentProcess();
            return new ProbeCpu((process.UserProcessorTime - User).TotalMilliseconds,
                (process.PrivilegedProcessorTime - System).TotalMilliseconds, elapsed.TotalMilliseconds,
                allocated, Quic?.Delta());
        }
    }

    internal static StartPoint Start()
    {
        var counters = ProbeQuicCounters.Capture();
        using var process = Process.GetCurrentProcess();
        var user = process.UserProcessorTime;
        var system = process.PrivilegedProcessorTime;
        var allocated = GC.GetTotalAllocatedBytes(precise: true);
        return new StartPoint(user, system, Stopwatch.GetTimestamp(), allocated, counters);
    }
}
