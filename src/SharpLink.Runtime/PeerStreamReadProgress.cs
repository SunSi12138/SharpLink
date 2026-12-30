namespace SharpLink.Runtime;

// One hint per physical peer client, with no reference back to the connection,
// read result or dispatcher. The reader never waits for a consumer to observe it.
internal sealed class PeerStreamReadProgress
{
    private long _remaining;

    internal void Report(long remaining) => Volatile.Write(ref _remaining, remaining);

    internal void Recheck(ref int signal)
    {
        var remaining = Volatile.Read(ref _remaining);
        if (remaining == 0 || !Thread.CurrentThread.IsThreadPoolThread)
            return;

        // No timed wait or yield. Stop on the first interval without progress
        // (including a stalled codec), or after at most eight short probes.
        // A stale hint may cost a probe but cannot suppress waiter registration.
        for (var attempt = 0; attempt < 8 && Volatile.Read(ref signal) == 0; attempt++)
        {
            Thread.SpinWait(24);
            var next = Volatile.Read(ref _remaining);
            if (next == 0 || next >= remaining)
                break;
            remaining = next;
        }
    }
}
