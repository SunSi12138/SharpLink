using System.Runtime.CompilerServices;

namespace SharpLink.Abstractions;

// Copied only into a temporary diagnostic worktree. All measured byte scopes
// are synchronous, disjoint and on the thread that executes the original site.
internal static class BaselineAllocationCensus
{
    internal enum Site
    {
        Hit, OwnerNew, DelegateNew, Returned, FullDrop, NonReusable,
        PrivateTimer, PrivateArm, TimerDispose, DeferredObserve,
        SharedRegistered, ShardRejected, ShardNew, DonorRegistered,
        HomeAttempt, HomeRejected, Count
    }

    private const int Sites = (int)Site.Count;
    private static readonly long[] Counts = new long[Sites];
    private static readonly long[] Bytes = new long[Sites];
    private static readonly long[] HomeAttempts = new long[8];
    private static readonly long[] HomeRejections = new long[8];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Record(Site site, long bytes = 0)
    {
        Interlocked.Increment(ref Counts[(int)site]);
        if (bytes != 0)
            Interlocked.Add(ref Bytes[(int)site], bytes);
    }

    internal static void Home(int index, bool rejected)
    {
        Record(rejected ? Site.HomeRejected : Site.HomeAttempt);
        Interlocked.Increment(ref (rejected ? HomeRejections : HomeAttempts)[index & 7]);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static byte[] AllocateControl() => new byte[512];

    internal static void ValidateCounter()
    {
        // Initialize the diagnostic arrays before any fixture measurement.
        _ = Counts.Length;
        var before = GC.GetAllocatedBytesForCurrentThread();
        var control = AllocateControl();
        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        GC.KeepAlive(control);
        if (bytes < 512)
            throw new InvalidOperationException("thread allocation control invisible");
    }

    internal static long[] Capture()
    {
        var stock = UnaryInterceptorDeadlineRace.BaselineStock();
        var values = new long[2 * Sites + 19];
        for (var i = 0; i < Sites; i++)
        {
            values[2 * i] = Volatile.Read(ref Counts[i]);
            values[2 * i + 1] = Volatile.Read(ref Bytes[i]);
        }
        for (var i = 0; i < 8; i++)
        {
            values[2 * Sites + i] = Volatile.Read(ref HomeAttempts[i]);
            values[2 * Sites + 8 + i] = Volatile.Read(ref HomeRejections[i]);
        }
        values[2 * Sites + 16] = stock.Retained;
        values[2 * Sites + 17] = stock.Occupied;
        values[2 * Sites + 18] = stock.Shards;
        return values;
    }
}
