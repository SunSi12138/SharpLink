using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

// Read-only diagnostic. Does not select a benchmark or change the original gate.
public static class DirectCpuCounterProbe
{
    public sealed class Observation
    {
        public string Name { get; set; }
        public uint PdhStatus { get; set; }
        public uint PdhValueStatus { get; set; }
        public uint PdhType { get; set; }
        public double? PdhPercent { get; set; }
        public long PdhFirstDelta { get; set; }
        public long PdhSecondDelta { get; set; }
        public ulong PdhTime1 { get; set; }
        public ulong PdhTime2 { get; set; }
        public double? NativePercent { get; set; }
        public long NativeIdleDelta { get; set; }
        public long NativeKernelDelta { get; set; }
        public long NativeUserDelta { get; set; }
    }

    public sealed class Window
    {
        public Observation[] Counters { get; set; }
        public double? SystemTimesPercent { get; set; }
        public double ElapsedMilliseconds { get; set; }
    }

    public static Window[] Read(int count, int interval, int windows)
    {
        if (!Environment.Is64BitProcess || GetActiveProcessorGroupCount() != 1 ||
            GetActiveProcessorCount(0) != count || Marshal.SizeOf<ProcessorInfo>() != 48 ||
            Marshal.SizeOf<RawValue>() != 40)
            throw new InvalidOperationException("Unverified native layout or processor group.");
        Check(PdhOpenQueryW(null, UIntPtr.Zero, out var query), "PDH open");
        try
        {
            var handles = new IntPtr[count + 1];
            for (int i = 0; i <= count; ++i)
            {
                var name = i == count ? "_Total" : i.ToString();
                Check(PdhAddEnglishCounterW(query, @"\Processor(" + name + @")\% Processor Time", UIntPtr.Zero, out handles[i]), name);
            }
            var output = new Window[windows];
            var processor = Take(count);
            var system = Totals();
            Check(PdhCollectQueryData(query), "PDH first collection");
            var raw = CaptureRaw(handles);
            for (int w = 0; w < windows; ++w)
            {
                var before = Stopwatch.GetTimestamp();
                Thread.Sleep(interval);
                var nextProcessor = Take(count);
                var nextSystem = Totals();
                Check(PdhCollectQueryData(query), "PDH next collection");
                var nextRaw = CaptureRaw(handles);
                var elapsed = Stopwatch.GetElapsedTime(before).TotalMilliseconds;
                var result = new Observation[count + 1];
                (long Idle, long Kernel, long User) total = (0,0,0);
                for (int i = 0; i < count; ++i)
                {
                    var delta = Difference(nextProcessor[i], processor[i]);
                    total = (total.Idle + delta.Idle, total.Kernel + delta.Kernel, total.User + delta.User);
                    result[i] = Build(handles[i], i.ToString(), raw[i], nextRaw[i], delta);
                }
                result[count] = Build(handles[count], "_Total", raw[count], nextRaw[count], total);
                output[w] = new Window { Counters = result, SystemTimesPercent = Busy(Difference(nextSystem, system)),
                                         ElapsedMilliseconds = elapsed };
                processor = nextProcessor;
                system = nextSystem;
                raw = nextRaw;
            }
            return output;
        }
        finally { PdhCloseQuery(query); }
    }


    public sealed class PairedWindow
    {
        public Window Fresh { get; set; }
        public Window Warm { get; set; }
        public bool FreshCollectedFirst { get; set; }
    }

    public static PairedWindow[] CompareFreshAndWarm(int count, int interval, int windows)
    {
        if (!Environment.Is64BitProcess || GetActiveProcessorGroupCount() != 1 ||
            GetActiveProcessorCount(0) != count || Marshal.SizeOf<ProcessorInfo>() != 48 ||
            Marshal.SizeOf<RawValue>() != 40)
            throw new InvalidOperationException("Unverified native layout or processor group.");

        var warm = OpenCounterSet(count);
        try
        {
            _ = ReadRawWindowEdge(warm);
            Thread.Sleep(interval);
            var output = new PairedWindow[windows];
            for (int w = 0; w < windows; w++)
            {
                var fresh = OpenCounterSet(count);
                try
                {
                    bool freshFirst = (w & 1) == 0;
                    var nativeStart = Take(count);
                    var globalStart = Totals();
                    var t = Stopwatch.GetTimestamp();
                    var first = ReadRawWindowEdge(freshFirst ? fresh : warm);
                    var otherFirst = ReadRawWindowEdge(freshFirst ? warm : fresh);
                    Thread.Sleep(interval);
                    var nativeEnd = Take(count);
                    var globalEnd = Totals();
                    var second = ReadRawWindowEdge(freshFirst ? fresh : warm);
                    var otherSecond = ReadRawWindowEdge(freshFirst ? warm : fresh);
                    var elapsed = Stopwatch.GetElapsedTime(t).TotalMilliseconds;

                    var delta = new (long Idle,long Kernel,long User)[count+1];
                    for (int i = 0; i < count; i++)
                    {
                        var v = Difference(nativeEnd[i], nativeStart[i]);
                        delta[i] = v;
                        delta[count] = (delta[count].Idle + v.Idle, delta[count].Kernel + v.Kernel,
                            delta[count].User + v.User);
                    }
                    var global = Busy(Difference(globalEnd, globalStart));
                    output[w] = new PairedWindow
                    {
                        Fresh = BuildWindow(fresh.Handles, freshFirst ? first : otherFirst,
                            freshFirst ? second : otherSecond, delta, global, elapsed),
                        Warm = BuildWindow(warm.Handles, freshFirst ? otherFirst : first,
                            freshFirst ? otherSecond : second, delta, global, elapsed),
                        FreshCollectedFirst = freshFirst
                    };
                }
                finally { PdhCloseQuery(fresh.Query); }
            }
            return output;
        }
        finally { PdhCloseQuery(warm.Query); }
    }

    static (IntPtr Query, IntPtr[] Handles) OpenCounterSet(int count)
    {
        Check(PdhOpenQueryW(null, UIntPtr.Zero, out var query), "PDH open");
        try
        {
            var handles = new IntPtr[count + 1];
            for (int i = 0; i <= count; i++)
            {
                var name = i == count ? "_Total" : i.ToString();
                Check(PdhAddEnglishCounterW(query, @"\Processor(" + name + @")\% Processor Time",
                    UIntPtr.Zero, out handles[i]), name);
            }
            return (query, handles);
        }
        catch
        {
            PdhCloseQuery(query);
            throw;
        }
    }

    static (uint Type, RawValue Data)[] ReadRawWindowEdge((IntPtr Query, IntPtr[] Handles) counters)
    {
        Check(PdhCollectQueryData(counters.Query), "PDH collect");
        return CaptureRaw(counters.Handles);
    }

    static Window BuildWindow(IntPtr[] handles, (uint Type, RawValue Data)[] start,
        (uint Type, RawValue Data)[] end, (long Idle,long Kernel,long User)[] native,
        double? globalPercent, double elapsed)
    {
        var counters = new Observation[handles.Length];
        for (int i = 0; i < handles.Length; i++)
            counters[i] = Build(handles[i], i == handles.Length - 1 ? "_Total" : i.ToString(), start[i], end[i], native[i]);
        return new Window { Counters = counters, SystemTimesPercent = globalPercent, ElapsedMilliseconds = elapsed };
    }


    public sealed class NativeWindow
    {
        public Observation[] Counters { get; set; }
        public double? GroupTotal { get; set; }
        public double ElapsedMilliseconds { get; set; }
    }

    public static NativeWindow[] ReadNativeOnly(int count, int interval, int windows)
    {
        if (!Environment.Is64BitProcess || GetActiveProcessorGroupCount() != 1 ||
            GetActiveProcessorCount(0) != count || Marshal.SizeOf<ProcessorInfo>() != 48)
            throw new InvalidOperationException("Unverified native layout or processor group.");

        var result = new NativeWindow[windows];
        for (int w = 0; w < windows; ++w)
        {
            var start = Take(count);
            var groupStart = Totals();
            var t = Stopwatch.GetTimestamp();
            Thread.Sleep(interval);
            var stop = Take(count);
            var groupStop = Totals();
            var elapsed = Stopwatch.GetElapsedTime(t).TotalMilliseconds;
            var observations = new Observation[count + 1];
            (long Idle,long Kernel,long User) aggregate = default;
            for (int i = 0; i < count; ++i)
            {
                var delta = Difference(stop[i], start[i]);
                observations[i] = ToNative(i.ToString(), delta);
                aggregate = (aggregate.Idle + delta.Idle, aggregate.Kernel + delta.Kernel,
                    aggregate.User + delta.User);
            }
            observations[count] = ToNative("_Total", aggregate);
            result[w] = new NativeWindow { Counters = observations, GroupTotal = Busy(Difference(groupStop, groupStart)),
                ElapsedMilliseconds = elapsed };
        }
        return result;
    }

    static Observation ToNative(string name, (long Idle,long Kernel,long User) delta)
        => new Observation { Name = name, NativePercent = Busy(delta), NativeIdleDelta = delta.Idle,
            NativeKernelDelta = delta.Kernel, NativeUserDelta = delta.User };

    static Observation Build(IntPtr handle, string name, (uint Type, RawValue Data) first,
                             (uint Type, RawValue Data) second, (long Idle, long Kernel, long User) cpu)
    {
        var status = PdhGetFormattedCounterValue(handle, 0x200, IntPtr.Zero, out var formatted);
        return new Observation
        {
            Name = name, PdhStatus = status, PdhValueStatus = formatted.Status, PdhType = second.Type,
            PdhPercent = status == 0 && formatted.Status <= 1 && double.IsFinite(formatted.Value) &&
                         formatted.Value >= 0 && formatted.Value <= 100 ? formatted.Value : (double?)null,
            PdhFirstDelta = second.Data.First - first.Data.First,
            PdhSecondDelta = second.Data.Second - first.Data.Second,
            PdhTime1 = first.Data.TimeStamp.Value, PdhTime2 = second.Data.TimeStamp.Value,
            NativePercent = Busy(cpu), NativeIdleDelta = cpu.Idle, NativeKernelDelta = cpu.Kernel,
            NativeUserDelta = cpu.User,
        };
    }

    static (uint, RawValue)[] CaptureRaw(IntPtr[] handles)
    {
        var data = new (uint, RawValue)[handles.Length];
        for (int i = 0; i < data.Length; ++i)
        {
            Check(PdhGetRawCounterValue(handles[i], out var type, out var raw), "PDH raw " + i);
            data[i] = (type, raw);
        }
        return data;
    }

    static ProcessorInfo[] Take(int count)
    {
        const int systemProcessorPerformanceInformation = 8;
        var buffer = new ProcessorInfo[count];
        var bytes = Marshal.SizeOf<ProcessorInfo>() * count;
        Check(NtQuerySystemInformation(systemProcessorPerformanceInformation, buffer, bytes, out var actual),
            "NtSystemProcessorPerformanceInformation");
        if (actual != bytes) throw new InvalidOperationException("The OS did not return every logical processor.");
        return buffer;
    }

    static ProcessorInfo Totals()
    {
        if (!GetSystemTimes(out var idle, out var kernel, out var user))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        return new ProcessorInfo { Idle=(long)idle.Value, Kernel=(long)kernel.Value, User=(long)user.Value };
    }

    static (long Idle,long Kernel,long User) Difference(ProcessorInfo t, ProcessorInfo s)
        => (t.Idle-s.Idle, t.Kernel-s.Kernel, t.User-s.User);

    static double? Busy((long Idle,long Kernel,long User) cpu)
    {
        long span = cpu.Kernel + cpu.User;
        if (cpu.Idle < 0 || cpu.Kernel < 0 || cpu.User < 0 || span <= 0 || cpu.Idle > span)
            return null;
        return 100.0 * (span - cpu.Idle) / span;
    }

    static void Check(uint code, string stage)
    { if (code != 0) throw new InvalidOperationException(stage + " returned 0x" + code.ToString("X8")); }

    [StructLayout(LayoutKind.Sequential)]
    struct ProcessorInfo { public long Idle, Kernel, User, Reserved1, Reserved2; public uint Reserved3; }

    [StructLayout(LayoutKind.Sequential)]
    struct FileTime { public uint Low, High; public ulong Value => ((ulong)High << 32) | Low; }

    [StructLayout(LayoutKind.Sequential)]
    struct RawValue { public uint Status; public FileTime TimeStamp; public long First, Second; public uint MultiCount; }

    [StructLayout(LayoutKind.Explicit, Size = 16)]
    struct FmtValue { [FieldOffset(0)] public uint Status; [FieldOffset(8)] public double Value; }

    [DllImport("pdh.dll", CharSet=CharSet.Unicode, ExactSpelling=true)] static extern uint PdhOpenQueryW(string source, UIntPtr data, out IntPtr query);
    [DllImport("pdh.dll", CharSet=CharSet.Unicode, ExactSpelling=true)] static extern uint PdhAddEnglishCounterW(IntPtr query, string path, UIntPtr data, out IntPtr counter);
    [DllImport("pdh.dll", ExactSpelling=true)] static extern uint PdhCollectQueryData(IntPtr query);
    [DllImport("pdh.dll", ExactSpelling=true)] static extern uint PdhGetRawCounterValue(IntPtr counter, out uint type, out RawValue raw);
    [DllImport("pdh.dll", ExactSpelling=true)] static extern uint PdhGetFormattedCounterValue(IntPtr counter, uint format, IntPtr type, out FmtValue formatted);
    [DllImport("pdh.dll", ExactSpelling=true)] static extern uint PdhCloseQuery(IntPtr query);
    [DllImport("ntdll.dll", ExactSpelling=true)] static extern uint NtQuerySystemInformation(int info, [Out] ProcessorInfo[] bytes, int capacity, out int actual);
    [DllImport("kernel32.dll", SetLastError=true)] static extern bool GetSystemTimes(out FileTime idle, out FileTime kernel, out FileTime user);
    [DllImport("kernel32.dll", ExactSpelling=true)] static extern ushort GetActiveProcessorGroupCount();
    [DllImport("kernel32.dll", ExactSpelling=true)] static extern uint GetActiveProcessorCount(ushort group);
}
