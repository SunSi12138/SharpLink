using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SharpLink.Benchmarks;

// One kernel wake per group, measured in the client CPU receipt. An overdue
// group never carries work forward; the next release is rescheduled and logged.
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
        long minSpacing = interval * 9 / 10;
        long due = Stopwatch.GetTimestamp();
        long worstLag = 0;
        long previousStart = 0, previousEnd = 0, observedMinSpacing = long.MaxValue, rephaseDebt = 0;
        int overruns = 0;
        var slips = new List<Slip>(16);
        var total = new Workers.Outcomes();
        for (int release = 0; release < n; release++)
        {
            WaitUntil(due);
            long started = Stopwatch.GetTimestamp();
            if (started < due || started < previousEnd || (release != 0 && started - previousStart < minSpacing))
                throw new InvalidOperationException("A release caught up or overlapped unfinished logical work.");
            if (release != 0) observedMinSpacing = Math.Min(observedMinSpacing, started - previousStart);
            worstLag = Math.Max(worstLag, started - due);
            var group = workers.Run(CallsPerWorkerPerRelease, invoke: true, latency, clearHistogram: release == 0);
            if (group.Error is not null)
                throw new InvalidOperationException("A paced release did not complete correctly.", group.Error);
            if (group.Completed != CallsPerRelease || group.Success != CallsPerRelease)
                throw new InvalidOperationException("The full admitted Retry batch must finish before the next release.");
            total = new(total.Completed + group.Completed, total.Success + group.Success, total.Deadline + group.Deadline,
                total.CallerCancel + group.CallerCancel, total.ClientPending + group.ClientPending, total.Items + group.Items, null);
            long ended = Stopwatch.GetTimestamp();
            long nominalNext = due + interval;
            long next = Math.Max(nominalNext, started + minSpacing);
            bool overrun = ended > nominalNext;
            if (overrun)
            {
                overruns++;
                next = Math.Max(next, ended + interval);
            }
            long debt = next - nominalNext;
            if (debt != 0)
            {
                slips.Add(new(release, started - due, ended - due, debt, overrun));
                rephaseDebt += debt;
            }
            (previousStart, previousEnd, due) = (started, ended, next);
        }
        WaitUntil(due);
        return new(total, n, overruns, worstLag * 1000d / Stopwatch.Frequency,
            interval, minSpacing, observedMinSpacing, rephaseDebt, slips.ToArray());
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

    internal readonly record struct Slip(int Release, long StartLagTicks, long FinishFromDueTicks, long DebtTicks, bool Overrun);
    internal readonly record struct Result(Workers.Outcomes Work, int Releases, int Overruns,
        double MaxReleaseLagMs, long IntervalTicks, long MinSpacingTicks, long ActualMinSpacingTicks,
        long RephaseDebtTicks, Slip[] Slips);
}
