namespace SharpLink.Runtime;

// Diagnostic only. One allocating-scope observation per synchronous site.
// Counters are cumulative across both peers; snapshot only at window edges.
internal static class C03ReadCrossingCensus
{
    private const int Stride = 6;
    private const int Sites = 11;
    private static readonly Lock CountGate = new();
    private static readonly long[] Counts = new long[Sites * Stride];

    internal static long Start() => GC.GetAllocatedBytesForCurrentThread();

    internal static long Stop(int site, long before)
    {
        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Record(site, bytes);
        return bytes;
    }

    internal static void Record(int site, long bytes)
    {
        if (bytes <= 0)
            return;
        var i = site * Stride;
        // Lock only positive observations, never zero-byte subscopes.
        lock (CountGate)
        {
            Counts[i]++;
            Counts[i + 1] += bytes;
            if (bytes == 32)
                Counts[i + 2]++;
            else if (bytes == 80)
                Counts[i + 3]++;
            else if (bytes == 216)
                Counts[i + 4]++;
            else
                Counts[i + 5]++;
        }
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

    internal const int Length = Sites * Stride + 4;

    internal static void CopyTo(long[] result, int offset)
    {
        lock (CountGate)
        {
            Array.Copy(Counts, 0, result, offset, Counts.Length);
        }
        result[offset + Counts.Length] = Volatile.Read(ref s_registrationCalls);
        result[offset + Counts.Length + 1] = Volatile.Read(ref s_completedBeforeRegistration);
        result[offset + Counts.Length + 2] = Volatile.Read(ref s_registration32);
        result[offset + Counts.Length + 3] = Volatile.Read(ref s_registration32AlreadyComplete);
    }
}
