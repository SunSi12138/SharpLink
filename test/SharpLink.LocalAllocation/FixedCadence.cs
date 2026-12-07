using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SharpLink.Benchmarks;

// One kernel wake per group, measured in the client CPU receipt. Never carry
// an overdue group forward as a burst: a missed cadence invalidates the arm.
internal sealed class FixedCadence : IDisposable
{
    internal const int TargetRpcPerSecond = 5_000;
    private const int CallsPerWorkerPerRelease = 8;
    internal const int CallsPerRelease = CallsPerWorkerPerRelease * Shape.C;
    private readonly SafeWaitHandle _timer;

    internal FixedCadence()
    {
        _timer = CreateWaitableTimerExW(0, null, 0x2, 0x00100002);
        if (_timer.IsInvalid)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "The hosted guest must support a high-resolution waitable timer.");
    }

    internal Result Run(Workers workers, int countPerWorker, bool latency)
    {
        if (countPerWorker <= 0 || countPerWorker % CallsPerWorkerPerRelease != 0)
            throw new ArgumentOutOfRangeException(nameof(countPerWorker));
        int n = countPerWorker / CallsPerWorkerPerRelease;
        long interval = Stopwatch.Frequency * CallsPerRelease / TargetRpcPerSecond;
        long due = Stopwatch.GetTimestamp();
        long worstLag = 0;
        int overruns = 0;
        var total = new Workers.Outcomes();
        for (int release = 0; release < n; release++)
        {
            WaitUntil(due);
            worstLag = Math.Max(worstLag, Stopwatch.GetTimestamp() - due);
            var group = workers.Run(CallsPerWorkerPerRelease, invoke: true, latency, clearHistogram: release == 0);
            if (group.Error is not null)
                throw new InvalidOperationException("A paced release did not complete correctly.", group.Error);
            total = new(total.Completed + group.Completed, total.Success + group.Success, total.Deadline + group.Deadline,
                total.CallerCancel + group.CallerCancel, total.ClientPending + group.ClientPending, total.Items + group.Items, null);
            due += interval;
            long ended = Stopwatch.GetTimestamp();
            if (ended > due)
            {
                overruns++;
                due = ended + interval;
            }
        }
        WaitUntil(due);
        return new(total, n, overruns, worstLag * 1000d / Stopwatch.Frequency);
    }

    private void WaitUntil(long due)
    {
        for (long remaining; (remaining = due - Stopwatch.GetTimestamp()) > 0;)
        {
            long relative = -Math.Max(1, (long)Math.Ceiling(remaining * (double)TimeSpan.TicksPerSecond / Stopwatch.Frequency));
            if (!SetWaitableTimerEx(_timer, in relative, 0, 0, 0, 0, 0))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not arm the cadence timer.");
            if (WaitForSingleObject(_timer, 2000) != 0)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "The cadence timer did not signal.");
        }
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

    internal readonly record struct Result(Workers.Outcomes Work, int Releases, int Overruns, double MaxReleaseLagMs);
}
