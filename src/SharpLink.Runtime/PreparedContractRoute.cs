namespace SharpLink.Runtime;

// The local publisher boundary is the actual prepared-frame append. Retire
// joins only publishers already admitted there, never a compressor or old call.
internal sealed partial class PreparedContractRoute(RpcSession session, ContractBindAck ack)
{
    private const int Retired = int.MinValue;
    // The sign bit closes admission; the remaining bits count admitted appends.
    private int _state;
    private TaskCompletionSource? _drained;

    // The decoded receipt owns its array until installation. Establish the
    // same signed MethodId order as the local declaration once, before the
    // session publishes this route. Never rely on the listener's wire order.
    private readonly ContractBindAck _ack = IndexReceipt(ack);

    private static ContractBindAck IndexReceipt(ContractBindAck receipt)
    {
        if (receipt.Routes is { Length: > 1 } routes)
            routes.AsSpan().Sort(static (a, b) => a.MethodId.CompareTo(b.MethodId));
        return receipt;
    }

    internal bool FromHandshake { get; set; }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal RpcRouteId GetRouteId(long methodId, int localMethodSlot = 0)
    {
        var routes = _ack.Routes;
        if (routes is not null && (uint)localMethodSlot < (uint)routes.Length &&
            routes[localMethodSlot].MethodId == methodId)
            return routes[localMethodSlot].RouteId;
        return FindMethod(routes, methodId);
    }

    // A different projection may contain additional methods or omit some.
    // A local ordinal is only a hint. A grant for the exact method is required.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static RpcRouteId FindMethod(ReadOnlySpan<RpcMethodRoute> routes, long methodId)
    {
        var lo = 0;
        var hi = routes.Length - 1;
        while (lo <= hi)
        {
            var index = (lo + hi) >>> 1;
            ref readonly var route = ref routes[index];
            if (route.MethodId == methodId)
                return route.RouteId;
            if (route.MethodId < methodId)
                lo = index + 1;
            else
                hi = index - 1;
        }
        throw new SharpLinkException(SharpLinkErrorCode.Unimplemented,
            "The peer did not bind the requested method on this physical session.");
    }

    internal long Token => _ack.BindingId;
    internal VersionTarget Target => _ack.Target;
    internal RpcHash128 Hash => _ack.Hash;
    internal ContractBindAck Acknowledgement => _ack;

    // Selection checks a snapshot; only TryEnter grants authority to append.
    // Retire closes that gate and drains the publishers admitted before its cut.
    internal bool IsOpenOn(RpcSession owner)
        => ReferenceEquals(owner, session) && Volatile.Read(ref _state) >= 0;

    // A router or codec can outlive a promotion or rollback. Only the same
    // generation handle can authorize a replacement on the original session.
    // Never invoke a user router a second time, even if a new pair was staged.
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal PreparedContractRoute RequireKeptRoute(RpcSession owner)
    {
        var kept = Volatile.Read(ref _generation)?.ReadOpenSelectionOn(owner)?.Primary;
        if (kept is null || ReferenceEquals(kept, this))
            throw new SharpLinkException(SharpLinkErrorCode.Unavailable, "This private binding is retired.");
        return kept;
    }

    internal bool TryEnter(RpcSession owner)
    {
        if (!ReferenceEquals(owner, session))
            return false;

        var state = Volatile.Read(ref _state);
        while (state >= 0)
        {
            var observed = Interlocked.CompareExchange(ref _state, checked(state + 1), state);
            if (observed == state)
                return true;
            state = observed;
        }
        return false;
    }

    internal void Leave()
    {
        if (Interlocked.Decrement(ref _state) == Retired)
            Volatile.Read(ref _drained)?.TrySetResult();
    }

    internal Task Retire()
    {
        var prior = Interlocked.Or(ref _state, Retired);
        if ((prior & int.MaxValue) == 0)
            return Task.CompletedTask;

        var drained = LazyInitializer.EnsureInitialized(ref _drained,
            static () => new(TaskCreationOptions.RunContinuationsAsynchronously));
        // Pair the last Leave's waiter check with a count check after publishing the waiter.
        if (Volatile.Read(ref _state) == Retired)
            drained.TrySetResult();
        return drained.Task;
    }
}
