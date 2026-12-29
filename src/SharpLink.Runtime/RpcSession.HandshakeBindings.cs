namespace SharpLink.Runtime;

internal sealed partial class RpcSession
{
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
