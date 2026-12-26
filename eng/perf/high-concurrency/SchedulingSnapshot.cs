using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace SharpLink.Benchmarks;

// Only compiled in the disposable Linux x64 scheduling builds.
internal readonly record struct SchedulingSnapshot(
    long Voluntary, long Involuntary, long UserUs, long SystemUs, long Completed, int Threads)
{
    internal static SchedulingSnapshot Capture()
    {
        if (!OperatingSystem.IsLinux() || !Environment.Is64BitProcess ||
            RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException("Scheduling requires a Linux x64 process.");

        const int RusageSelf = 0;
        if (GetResourceUsage(RusageSelf, out var usage) != 0)
            throw new InvalidOperationException($"getrusage failed with errno {Marshal.GetLastPInvokeError()}.");

        return new(usage.Voluntary, usage.Involuntary,
            checked(usage.UserSeconds * 1_000_000 + usage.UserMicroseconds),
            checked(usage.SystemSeconds * 1_000_000 + usage.SystemMicroseconds),
            ThreadPool.CompletedWorkItemCount, ThreadPool.ThreadCount);
    }

    internal object Since(SchedulingSnapshot before) => new
    {
        voluntarySwitches = Voluntary - before.Voluntary,
        involuntarySwitches = Involuntary - before.Involuntary,
        userUs = UserUs - before.UserUs,
        systemUs = SystemUs - before.SystemUs,
        completedWorkItems = Completed - before.Completed,
        poolThreadsStart = before.Threads,
        poolThreadsEnd = Threads
    };

    [DllImport("libc", EntryPoint = "getrusage", SetLastError = true)]
    private static extern int GetResourceUsage(int who, out ResourceUsage usage);

    // Linux x86-64 LP64 struct rusage: two timevals, twelve omitted longs, ru_nvcsw, ru_nivcsw.
    // The first 144 bytes cover all fields. Allow for musl's trailing 16 reserved longs too.
    [StructLayout(LayoutKind.Explicit, Size = 144 + 16 * 8)]
    private struct ResourceUsage
    {
        [FieldOffset(0)] public long UserSeconds;
        [FieldOffset(8)] public long UserMicroseconds;
        [FieldOffset(16)] public long SystemSeconds;
        [FieldOffset(24)] public long SystemMicroseconds;
        [FieldOffset(128)] public long Voluntary;
        [FieldOffset(136)] public long Involuntary;
    }
}
