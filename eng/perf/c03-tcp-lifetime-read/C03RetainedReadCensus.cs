namespace SharpLink.Runtime;

// Temporary census only. Exact current-thread synchronous scopes, not
// per-object allocation tracing. Never part of a shipping binary.
internal static class C03RetainedReadCensus
{
    private const int Stride = 5;
    private static readonly long[] Counters = new long[8 * Stride];
    [ThreadStatic] private static bool t_start;

    internal static long Start()
    {
        t_start = true;
        return GC.GetAllocatedBytesForCurrentThread();
    }

    internal static void EndStart(long before)
    {
        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        t_start = false;
        Record(0, bytes);
    }

    internal static long BeginFinish()
        => t_start ? -1 : GC.GetAllocatedBytesForCurrentThread();

    internal static void EndFinish(long before)
        => EndOutsideStart(2 * Stride, before);

    internal static void EndOutsideStart(int offset, long before)
    {
        if (before >= 0)
            Record(offset, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    internal static void Record(int offset, long bytes)
    {
        if (bytes <= 0)
            return;
        Interlocked.Increment(ref Counters[offset]);
        Interlocked.Add(ref Counters[offset + 1], bytes);
        if (bytes == 216)
            Interlocked.Increment(ref Counters[offset + 2]);
        if (bytes == 80)
            Interlocked.Increment(ref Counters[offset + 3]);
        if (bytes == 32)
            Interlocked.Increment(ref Counters[offset + 4]);
    }

    internal static long[] Capture()
    {
        var result = new long[Counters.Length];
        for (var i = 0; i < result.Length; i++)
            result[i] = Volatile.Read(ref Counters[i]);
        return result;
    }
}
