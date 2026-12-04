using System.Runtime.CompilerServices;

namespace SharpLink.Server;

internal sealed partial class ServerConnectionState
{
    // Low two bits are phase, next four bits are the slot identity. The high
    // bits are a non-wrapping per-slot generation. The copyable dispatch handle
    // remains two words; stale aliases cannot claim a different slot or rental.
    private const int PlainSlotCount = 16;
    private const int PlainSlotShift = 2;
    private const long PlainPhaseMask = 3;
    private const long PlainTagMask = PlainSlotCount * (1L << PlainSlotShift) - 1;
    private const long PlainGenerationStep = PlainTagMask + 1;
    private const long PlainReserved = 1;
    private const long PlainActive = 2;
    private const long PlainReleasing = 3;
    private const long PlainRetired = long.MinValue;
    private readonly ServerCallAdmission? _plainRequestPermitAdmission;
    private PlainPermitStates _plainRequestPermitStates;

    // Fixed inline storage: no per-call or per-connection array object. This
    // is only a reuse cache, never an admission limit or a decode owner.
    [InlineArray(PlainSlotCount)]
    private struct PlainPermitStates
    {
        private long _element0;
    }

    internal bool TryRentPlainRequestPermit(ServerCallAdmission admission, out ServerDispatchPermit permit)
    {
        if (ReferenceEquals(_plainRequestPermitAdmission, admission))
        {
            // Keep the first-slot common case and probe a bounded number of
            // alternatives. An exhausted/busy cache still uses the heap fallback.
            for (var index = 0; index < PlainSlotCount; index++)
            {
                ref var slot = ref _plainRequestPermitStates[index];
                var state = Volatile.Read(ref slot);
                if ((state & PlainPhaseMask) != 0 || state < 0 || state > long.MaxValue - PlainGenerationStep)
                    continue;

                var generation = ((state & ~PlainTagMask) + PlainGenerationStep) |
                    ((long)index << PlainSlotShift);
                if (Interlocked.CompareExchange(ref slot, generation | PlainReserved, state) != state)
                    continue;

                permit = new ServerDispatchPermit(this, generation);
                return true;
            }
        }

        permit = default;
        return false;
    }

    private ref long PlainPermitSlot(long generation)
        => ref _plainRequestPermitStates[(int)((generation >> PlainSlotShift) & (PlainSlotCount - 1))];

    internal bool IsPlainRequestPermitReserved(long generation)
        => Volatile.Read(ref PlainPermitSlot(generation)) == (generation | PlainReserved);

    internal bool IsPlainRequestPermitActive(long generation)
        => Volatile.Read(ref PlainPermitSlot(generation)) == (generation | PlainActive);

    internal void ActivatePlainRequestPermit(long generation)
    {
        var reserved = generation | PlainReserved;
        var previous = Interlocked.CompareExchange(ref PlainPermitSlot(generation), generation | PlainActive, reserved);
        if (previous == reserved)
            return;
        if (previous == (generation | PlainActive))
            throw new InvalidOperationException("Only a reserved call permit can be activated.");
        throw new ObjectDisposedException(nameof(ServerRequestPermit));
    }

    internal void ReleasePlainRequestPermit(long generation)
    {
        ref var slot = ref PlainPermitSlot(generation);
        SpinWait spinner = default;
        while (true)
        {
            var state = Volatile.Read(ref slot);
            if ((state & ~PlainPhaseMask) != generation || state == generation)
                return;
            if ((state & PlainPhaseMask) == PlainReleasing)
            {
                // A duplicate Dispose cannot finish before the winner has
                // returned both capacity counters for this exact rental.
                spinner.SpinOnce();
                continue;
            }
            if (Interlocked.CompareExchange(ref slot, generation | PlainReleasing, state) != state)
                continue;

            try
            {
                _plainRequestPermitAdmission!.ReleaseCall(this);
            }
            catch
            {
                Volatile.Write(ref slot, PlainRetired);
                throw;
            }
            Volatile.Write(ref slot, generation);
            return;
        }
    }
}
