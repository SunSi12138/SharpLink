namespace SharpLink.Server;

internal sealed partial class ServerConnectionState
{
    // Generation and phase must change in one CAS: a stale copied lease never owns
    // the new request's slot. Free retains the last generation to avoid ABA.
    private const long PlainPhaseMask = 3;
    private const long PlainReserved = 1;
    private const long PlainActive = 2;
    private const long PlainReleasing = 3;
    private const long PlainRetired = long.MinValue;
    private readonly ServerCallAdmission? _plainRequestPermitAdmission;
    private long _plainRequestPermitState;

    internal bool TryRentPlainRequestPermit(ServerCallAdmission admission, out ServerDispatchPermit permit)
    {
        var state = Volatile.Read(ref _plainRequestPermitState);
        if (ReferenceEquals(_plainRequestPermitAdmission, admission) &&
            (state & PlainPhaseMask) == 0 && state >= 0 && state < long.MaxValue - 3)
        {
            var generation = state + PlainPhaseMask + 1;
            if (Interlocked.CompareExchange(ref _plainRequestPermitState, generation | PlainReserved, state) == state)
            {
                permit = new ServerDispatchPermit(this, generation);
                return true;
            }
        }
        permit = default;
        return false;
    }

    internal bool IsPlainRequestPermitReserved(long generation)
        => Volatile.Read(ref _plainRequestPermitState) == (generation | PlainReserved);

    internal bool IsPlainRequestPermitActive(long generation)
        => Volatile.Read(ref _plainRequestPermitState) == (generation | PlainActive);

    internal void ActivatePlainRequestPermit(long generation)
    {
        var reserved = generation | PlainReserved;
        var previous = Interlocked.CompareExchange(ref _plainRequestPermitState, generation | PlainActive, reserved);
        if (previous == reserved)
            return;
        if (previous == (generation | PlainActive))
            throw new InvalidOperationException("Only a reserved call permit can be activated.");
        throw new ObjectDisposedException(nameof(ServerRequestPermit));
    }

    internal void ReleasePlainRequestPermit(long generation)
    {
        SpinWait spinner = default;
        while (true)
        {
            var state = Volatile.Read(ref _plainRequestPermitState);
            if ((state & ~PlainPhaseMask) != generation || state == generation)
                return;
            if ((state & PlainPhaseMask) == PlainReleasing)
            {
                // Like the heap permit, another Dispose of this lease must not
                // finish before the release winner has returned both counters.
                spinner.SpinOnce();
                continue;
            }
            if (Interlocked.CompareExchange(ref _plainRequestPermitState, generation | PlainReleasing, state) != state)
                continue;

            try
            {
                _plainRequestPermitAdmission!.ReleaseCall(this);
            }
            catch
            {
                // An invariant failure cannot be made safe by reusing the slot.
                Volatile.Write(ref _plainRequestPermitState, PlainRetired);
                throw;
            }
            Volatile.Write(ref _plainRequestPermitState, generation);
            return;
        }
    }
}
