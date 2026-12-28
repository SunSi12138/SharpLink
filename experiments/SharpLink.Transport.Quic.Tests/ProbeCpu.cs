using System.Diagnostics;

namespace SharpLink.Transport.Quic.Tests;

internal readonly record struct ProbeCpu(double UserMs, double SystemMs, double ElapsedMs)
{
    // Process-wide times include transport workers outside the managed thread pool.
    internal readonly record struct StartPoint(TimeSpan User, TimeSpan System, long Timestamp)
    {
        internal ProbeCpu Finish()
        {
            var elapsed = Stopwatch.GetElapsedTime(Timestamp);
            using var process = Process.GetCurrentProcess();
            return new ProbeCpu((process.UserProcessorTime - User).TotalMilliseconds,
                (process.PrivilegedProcessorTime - System).TotalMilliseconds, elapsed.TotalMilliseconds);
        }
    }

    internal static StartPoint Start()
    {
        using var process = Process.GetCurrentProcess();
        return new StartPoint(process.UserProcessorTime, process.PrivilegedProcessorTime, Stopwatch.GetTimestamp());
    }
}
