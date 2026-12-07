using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SharpLink.Benchmarks;

internal sealed class BatchClock : IDisposable
{
    // The original proof releases on a high-resolution waitable clock. Linux's
    // nanosleep is relative to CLOCK_MONOTONIC; recheck the same Stopwatch target after EINTR.
    internal void WaitUntil(long target)
    {
        for (long remaining; (remaining = target - Stopwatch.GetTimestamp()) > 0;)
        {
            var ns = Math.Max(1, (long)Math.Ceiling(remaining * 1_000_000_000.0 / Stopwatch.Frequency));
            Timespec delay = new() { Seconds = ns / 1_000_000_000, Nanoseconds = ns % 1_000_000_000 };
            if (nanosleep(in delay, 0) != 0)
            {
                int error = Marshal.GetLastPInvokeError();
                if (error != 4) // EINTR, Linux errno
                    throw new Win32Exception(error, "Linux batch clock could not sleep.");
            }
        }
    }

    public void Dispose() {}

    [StructLayout(LayoutKind.Sequential)]
    private struct Timespec
    {
        public long Seconds;
        public long Nanoseconds;
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int nanosleep(in Timespec duration, nint unslept);
}
