namespace SharpLink.Runtime;

// Diagnostic only. One allocating-scope observation per synchronous site.
// Counters are cumulative across both peers; snapshot only at window edges.
internal static class C03ReadCrossingCensus
{
    private const int Stride = 6;
    private static readonly long[] Counts = new long[8 * Stride];

    internal static long Start() => GC.GetAllocatedBytesForCurrentThread();

    internal static long Stop(int site, long before)
    {
        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        if (bytes <= 0)
            return bytes;
        var i = site * Stride;
        Interlocked.Increment(ref Counts[i]);
        Interlocked.Add(ref Counts[i + 1], bytes);
        if (bytes == 32)
            Interlocked.Increment(ref Counts[i + 2]);
        else if (bytes == 80)
            Interlocked.Increment(ref Counts[i + 3]);
        else if (bytes == 216)
            Interlocked.Increment(ref Counts[i + 4]);
        else
            Interlocked.Increment(ref Counts[i + 5]);
        return bytes;
    }

    private static long s_registrationCalls, s_completedBeforeRegistration;
    private static long s_registration32, s_registration32AlreadyComplete;

    // Only on the diagnostic arm. Observe status immediately before
    // registration, outside the measured registration extent. A false
    // observation cannot exclude a completion in the subsequent race.
    internal static void Registration(long bytes, bool completed)
    {
        Interlocked.Increment(ref s_registrationCalls);
        if (completed)
            Interlocked.Increment(ref s_completedBeforeRegistration);
        if (bytes == 32)
        {
            Interlocked.Increment(ref s_registration32);
            if (completed)
                Interlocked.Increment(ref s_registration32AlreadyComplete);
        }
    }

    internal const int Length = 8 * Stride + 4;

    internal static void CopyTo(long[] result, int offset)
    {
        for (var i = 0; i < Counts.Length; i++)
            result[offset + i] = Volatile.Read(ref Counts[i]);
        result[offset + Counts.Length] = Volatile.Read(ref s_registrationCalls);
        result[offset + Counts.Length + 1] = Volatile.Read(ref s_completedBeforeRegistration);
        result[offset + Counts.Length + 2] = Volatile.Read(ref s_registration32);
        result[offset + Counts.Length + 3] = Volatile.Read(ref s_registration32AlreadyComplete);
    }
}
