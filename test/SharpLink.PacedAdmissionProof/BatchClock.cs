using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SharpLink.Benchmarks;

// The same high resolution waitable timer used by the previous fixed-rate proof.
internal sealed class BatchClock : IDisposable
{
    private readonly SafeWaitHandle _timer = OpenTimer();

    internal void WaitUntil(long target)
    {
        for (long remaining; (remaining = target - Stopwatch.GetTimestamp()) > 0;)
        {
            long due = -Math.Max(1, (long)Math.Ceiling(remaining * (double)TimeSpan.TicksPerSecond / Stopwatch.Frequency));
            if (!SetWaitableTimerEx(_timer, in due, 0, 0, 0, 0, 0) || WaitForSingleObject(_timer, 1000) != 0)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "High-resolution release timer did not signal.");
        }
    }

    private static SafeWaitHandle OpenTimer()
    {
        var handle = CreateWaitableTimerExW(0, null, 0x2, 0x00100002);
        if (handle.IsInvalid)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not create the release timer.");
        return handle;
    }

    public void Dispose() => _timer.Dispose();

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeWaitHandle CreateWaitableTimerExW(nint attributes, string? name, uint flags, uint desiredAccess);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWaitableTimerEx(SafeWaitHandle timer, in long dueTime, int period,
        nint callback, nint state, nint wakeContext, uint tolerableDelay);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeWaitHandle handle, uint milliseconds);
}
