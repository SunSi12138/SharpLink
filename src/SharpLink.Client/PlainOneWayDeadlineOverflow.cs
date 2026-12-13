using System.Numerics;

namespace SharpLink.Client;

// The original slot serves the uncontended path. Only real contention allocates
// this small bank; each timer is created on its first rent, not with the bank.
internal sealed class PlainOneWayDeadlineOverflow(TimeProvider clock) : IDisposable
{
    internal const int Capacity = 7;
    private const int Closed = -1;

    private readonly Lock _createGate = new();
    private readonly PlainOneWayDeadlineWaiter?[] _slots = new PlainOneWayDeadlineWaiter?[Capacity];
    private int _available = (1 << Capacity) - 1;

    internal PlainOneWayDeadlineWaiter? TryReserve(RpcDeadline deadline)
    {
        var available = Volatile.Read(ref _available);
        while (available > 0)
        {
            var index = BitOperations.TrailingZeroCount((uint)available);
            var bit = 1 << index;
            var observed = Interlocked.CompareExchange(ref _available, available & ~bit, available);
            if (observed != available)
            {
                available = observed;
                continue;
            }

            var slot = Volatile.Read(ref _slots[index]) ?? CreateSlot(index, bit);
            if (slot is not null && slot.TryReserve(deadline))
                return slot;

            Release(bit);
            return null;
        }

        return null;
    }

    private PlainOneWayDeadlineWaiter? CreateSlot(int index, int bit)
    {
        lock (_createGate)
        {
            if (Volatile.Read(ref _available) == Closed)
                return null;
            var slot = new PlainOneWayDeadlineWaiter(clock, () => Release(bit));
            Volatile.Write(ref _slots[index], slot);
            return slot;
        }
    }

    private void Release(int bit)
    {
        // The waiter calls this only after the caller consumes or skips the result
        // AND the physical completion no longer has a frame reference to the slot.
        // Closed is all bits set. OR leaves that terminal state unchanged, even
        // when a drain races several returns, without an additional CAS retry.
        Interlocked.Or(ref _available, bit);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _available, Closed) == Closed)
            return;
        lock (_createGate)
        {
            foreach (var slot in _slots)
                slot?.Dispose();
        }
    }
}
