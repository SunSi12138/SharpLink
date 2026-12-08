using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SharpLink.Benchmarks;

internal sealed class NarrowCadence(int periodMicroseconds) : IDisposable
{
    private readonly SafeWaitHandle _timer = OpenTimer();
    private readonly long _interval = Stopwatch.Frequency * periodMicroseconds / 1_000_000;

    internal Receipt Run(Workers workers, int groups, int callsPerWorker, bool latency)
    {
        long due = Stopwatch.GetTimestamp(), pm = _interval * 9 / 10;
        long previousStart = 0, previousEnd = 0, minGap = long.MaxValue, lag = 0, debt = 0;
        var durations = new long[groups];
        var slips = new List<Slip>(8);
        int missed = 0;
        var total = new Workers.Outcomes();
        for (int i = 0; i < groups; i++)
        {
            WaitUntil(due);
            long start = Stopwatch.GetTimestamp();
            if (start < due || start < previousEnd || (i != 0 && start - previousStart < pm))
                throw new InvalidOperationException("Release overlaps an unfinished batch or catches up a skipped slot.");
            if (i != 0) minGap = Math.Min(minGap, start - previousStart);
            lag = Math.Max(lag, start - due);
            var cell = workers.Run(callsPerWorker, invoke: true, latency, clearHistogram: i == 0);
            var expected = Shape.C * callsPerWorker;
            if (cell.Error is not null || cell.Completed != expected || cell.Success != expected)
                throw new InvalidOperationException("The complete logical batch must drain before the next release.", cell.Error);
            long end = Stopwatch.GetTimestamp();
            durations[i] = end - start;
            total = new(total.Completed + cell.Completed, total.Success + cell.Success, total.Deadline + cell.Deadline,
                total.CallerCancel + cell.CallerCancel, total.ClientPending + cell.ClientPending, total.Items + cell.Items, null);
            long nominal = due + _interval, next = Math.Max(nominal, start + pm);
            bool overrun = end > nominal;
            if (overrun)
            {
                missed++;
                next = Math.Max(next, end + _interval);
            }
            if (next != nominal)
            {
                debt += next - nominal;
                slips.Add(new(i, start - due, end - due, next - nominal, overrun));
            }
            (previousStart, previousEnd, due) = (start, end, next);
        }
        WaitUntil(due);
        Array.Sort(durations);
        long p995 = durations[(int)Math.Ceiling(durations.Length * 0.995) - 1];
        return new(total, new(groups, _interval, pm, minGap, missed, lag, debt, p995, durations[^1], slips.ToArray()));
    }

    private void WaitUntil(long target)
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
        var h = CreateWaitableTimerExW(0, null, 0x2, 0x00100002);
        if (h.IsInvalid)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not create the per-process release timer.");
        return h;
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
    internal readonly record struct Slip(int Release, long WakeLag, long CompletionFromDue, long Debt, bool Overrun);
    internal readonly record struct Receipt(Workers.Outcomes Work, Summary Audit);
    internal readonly record struct Summary(int Releases, long Interval, long MinSpacing, long ObservedMinSpacing,
        int Overruns, long MaximumWakeLag, long Debt, long P995Batch, long MaximumBatch, Slip[] Slips);
}
