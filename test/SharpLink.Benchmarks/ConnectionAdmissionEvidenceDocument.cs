using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;

namespace SharpLink.Benchmarks;

public sealed class ConnectionAdmissionEvidenceDocument
{
    public string Commit { get; set; } = string.Empty;
    public string Framework { get; set; } = string.Empty;
    public string Os { get; set; } = string.Empty;
    public int ProcessorCount { get; set; }
    public string Note { get; set; } = string.Empty;
    public IReadOnlyList<ConnectionAdmissionScenarioResult> Scenarios { get; set; } = [];
}

public sealed class ConnectionAdmissionScenarioResult
{
    public string Scenario { get; set; } = string.Empty;
    public int Connections { get; set; }
    public int Rounds { get; set; }
    public double ConnectMs { get; set; }
    public long ConnectFailures { get; set; }
    public IReadOnlyList<string> ConnectFailureSamples { get; set; } = [];
    public ProcessSample Baseline { get; set; } = new();
    public ProcessSample Peak { get; set; } = new();
    public long ReadyConnectionsObserved { get; set; }
    public long AdmittedConnectionsObserved { get; set; }
    public long RejectedConnectionsObserved { get; set; }
    public double StopMs { get; set; }
    public bool SocketFdsReturnedToBaseline { get; set; }
    public IReadOnlyList<double> RoundWallMs { get; set; } = [];
    public IReadOnlyList<double> RoundCpuMs { get; set; } = [];
    public IReadOnlyList<long> RoundFailures { get; set; } = [];
}

public sealed class ProcessSample
{
    public long FdCount { get; set; }
    public long ThreadCount { get; set; }
    public long WorkingSetBytes { get; set; }
    public long GcHeapBytes { get; set; }
    public long TotalAllocatedBytes { get; set; }
    public double CpuTimeMs { get; set; }

    public static ProcessSample Capture() => new()
    {
        FdCount = LinuxProcessProbe.CountSocketFds(),
        ThreadCount = LinuxProcessProbe.CountThreads(),
        WorkingSetBytes = LinuxProcessProbe.ReadVmRssBytes(),
        GcHeapBytes = GC.GetTotalMemory(forceFullCollection: false),
        TotalAllocatedBytes = GC.GetTotalAllocatedBytes(precise: true),
        CpuTimeMs = Process.GetCurrentProcess().TotalProcessorTime.TotalMilliseconds
    };
}

internal static class LinuxProcessProbe
{
    private static readonly bool SIsLinux = OperatingSystem.IsLinux();

    internal static long CountSocketFds()
    {
        if (!SIsLinux)
            return -1;
        long count = 0;
        foreach (var entry in Directory.EnumerateFileSystemEntries("/proc/self/fd"))
        {
            try
            {
                var target = new FileInfo(entry).LinkTarget;
                if (target?.StartsWith("socket:[", StringComparison.Ordinal) == true)
                    count++;
            }
            catch (IOException)
            {
            }
        }
        return count;
    }

    internal static long CountThreads()
    {
        if (!SIsLinux)
            return -1;
        return Directory.EnumerateFileSystemEntries("/proc/self/task").LongCount();
    }

    internal static long ReadVmRssBytes()
    {
        if (!SIsLinux)
            return -1;
        foreach (var line in File.ReadLines("/proc/self/status"))
        {
            if (!line.StartsWith("VmRSS:", StringComparison.Ordinal))
                continue;
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2 &&
                long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var kb))
            {
                return kb * 1024;
            }
        }
        return -1;
    }
}
