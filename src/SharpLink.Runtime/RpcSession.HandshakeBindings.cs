namespace SharpLink.Runtime;

internal sealed partial class RpcSession
{
    // Physical peers can carry nested requests and backpressure on both
    // directions. Keep their bootstrap and small-buffer transports serial.
    internal bool SupportsBootstrapBindWindow =>
        !SupportsPeerRpc && _transport is SocketTransportConnection or TlsStreamTransportConnection;

    // Called before the client publishes the connection or starts its read loop.
    // Validate the complete set before installing any per-contract receipt.
    internal void InstallHandshakeBindings(ReadOnlySpan<ContractBindAck> bindings)
    {
        if (bindings.IsEmpty)
            return;
        if (Role != RpcSessionRole.Client)
            throw InvalidContractBindingFrame("Only an outbound session can install handshake routes.");
        lock (_preparedBindingGate)
        {
            var authority = bindings[0].Authority;
            if (_preparedBindings.Count != 0 || (_versionSessionAuthority != default && _versionSessionAuthority != authority))
                throw InvalidContractBindingFrame("Handshake routes have already been published.");
            var contracts = new BindingIdentitySet<long>();
            var grants = new BindingIdentitySet<int>();
            var slots = new BindingIdentitySet<uint>();
            foreach (ref readonly var ack in bindings)
            {
                if (!contracts.Add(ack.Contract) || ack.Authority != authority)
                    throw InvalidContractBindingFrame("Duplicate contract or mismatched session authority in handshake.");
                if (ack.Status != ContractBindStatus.Bound)
                    continue;
                if (!ContractBindingWire.IsBindingId(ack.BindingId) || !grants.Add(ContractBindingWire.SlotIndex(ack.BindingId)))
                    throw InvalidContractBindingFrame("Invalid or duplicate handshake grant.");
                foreach (var route in ack.Routes.AsSpan())
                    if (!route.RouteId.IsValid || !slots.Add(route.RouteId.SlotIndex))
                        throw InvalidContractBindingFrame("Invalid or duplicate handshake route.");
            }
            _versionSessionAuthority = authority;
            foreach (ref readonly var ack in bindings)
                if (ack.Status == ContractBindStatus.Bound)
                    _preparedBindings.Add(ack.Contract, new PreparedContractRoute(this, ack) { FromHandshake = true });
        }
    }

    // Only after the last Bind can we compare the prefix, every window
    // and any serial tail. An intervening invalidation or slot reuse may
    // have legitimately removed one of the earlier grants.
    internal void ValidateBootstrapGrants(CancellationToken ct)
    {
        Span<ulong> bindings = stackalloc ulong[ContractBindingWire.BindingLimit / 64];
        Span<ulong> routes = stackalloc ulong[64];
        bindings.Clear();
        routes.Clear();

        // Dense small sessions need only the stack. For higher 24-bit route
        // indices, allocate 4 KiB pages on demand (at most 2 MiB of bits).
        const int pageShift = 15;
        const int pageSize = 1 << pageShift;
        ulong[][]? pages = null;
        lock (_preparedBindingGate)
        {
            EnsureLocalBindingControlReady();
            foreach (var (_, route) in _preparedBindings)
            {
                ct.ThrowIfCancellationRequested();
                if (!Mark(bindings, ContractBindingWire.SlotIndex(route.Token)))
                    throw InvalidContractBindingFrame("Duplicate live binding slot during bootstrap.");
                foreach (var entry in route.Acknowledgement.Routes.AsSpan())
                {
                    var slot = (int)entry.RouteId.SlotIndex;
                    if (slot < routes.Length * 64)
                    {
                        if (Mark(routes, slot))
                            continue;
                    }
                    else
                    {
                        pages ??= new ulong[((int)RpcRouteId.MaxSlotIndex >> pageShift) + 1][];
                        var page = pages[slot >> pageShift] ??= new ulong[pageSize / 64];
                        if (Mark(page, slot & (pageSize - 1)))
                            continue;
                    }
                    throw InvalidContractBindingFrame("Duplicate live method route slot during bootstrap.");
                }
            }
        }
        ct.ThrowIfCancellationRequested();

        static bool Mark(Span<ulong> words, int slot)
        {
            ref var word = ref words[slot >> 6];
            var bit = 1UL << (slot & 63);
            if ((word & bit) != 0)
                return false;
            word |= bit;
            return true;
        }
    }

    // Overflow Bind replies pass through the ordinary invalidation/retirement path.
    // Mark only the original receipt, never a concurrent replacement.
    internal void MarkHandshakeBinding(ContractBindAck ack)
    {
        lock (_preparedBindingGate)
        {
            if (_preparedBindings.TryGetValue(ack.Contract, out var existing) && existing.Acknowledgement == ack)
                existing.FromHandshake = true;
        }
    }

    internal bool TryCaptureHandshakeRoute(long contractId, RpcHash128 hash, out PreparedContractRoute route)
    {
        lock (_preparedBindingGate)
        {
            if (_preparedBindings.TryGetValue(contractId, out var candidate) && candidate.FromHandshake &&
                candidate.Hash == hash && candidate.IsOpenOn(this))
            {
                route = candidate;
                return true;
            }
        }
        route = null!;
        return false;
    }
}
