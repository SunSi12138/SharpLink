using System.Reflection;

namespace SharpLink.Server;

internal sealed partial class SharpLinkServer
{
    private readonly Guid _bindingRegistryEpoch = Guid.NewGuid();
    private long _bindingPublicationGeneration = 1;

    private static SharpLinkException PreparedBindingRetiredError() =>
        new(SharpLinkErrorCode.Unavailable, "This private binding was retired before business admission.");

    private async ValueTask HandleContractBindAsync(
        ServerConnectionState connection, ulong operation, ContractBind bind, CancellationToken ct)
    {
        var session = connection.Session;
        session.EnsureContractBindingReady(RpcSessionRole.Server);
        var table = connection.PreparedBindings;
        table.ObserveOperation(operation);
        var authority = new VersionSessionAuthority(_desiredSessionServerInstanceId,
            _bindingRegistryEpoch, connection.VersionSessionIdentity);
        ContractBindAck ack = new(ContractBindStatus.Unavailable, bind.Contract, bind.Hash, authority, 0, default);
        lock (_registryGate)
        {
            if (CurrentState == ServerState.Running && connection.LifecycleState == ServerConnectionLifecycleState.Ready)
            {
                if (!Volatile.Read(ref _services).TryGetValue(bind.Contract, out var service))
                    ack = ack with { Status = ContractBindStatus.Missing };
                else if (service.RegisteredContractFingerprint != bind.Hash)
                    ack = ack with { Status = ContractBindStatus.Incompatible };
                else if (service.AcceptsCalls)
                {
                    var target = service.VersionTarget;
                    if (bind.Expected != default && bind.Expected != target)
                        ack = ack with { Status = ContractBindStatus.Superseded };
                    else if (!session.MayBindVersionTarget(target))
                        ack = ack with { Status = ContractBindStatus.Unavailable };
                    else if (table.TryInstall(service, out var token))
                        ack = ack with { Status = ContractBindStatus.Bound, Target = target, BindingId = token };
                    else
                        ack = ack with { Status = ContractBindStatus.Full };
                }
            }
        }

        // The successful exact selection is captured before publication.
        // No external work or send-pump wait is part of the registry gate.
        using var timer = new CancellationTokenSource(TimeSpan.FromSeconds(5), _runtimeContext.TimeProvider);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct, timer.Token);
        await session.SendContractBindAckAsync(operation, ack, budget.Token).ConfigureAwait(false);
    }

    // Fixture receipt getter queries the actual currently installed Assembly,
    // not a published future/replace receipt API.
    internal VersionTarget ReadVersionTarget(Assembly assembly, long contract)
    {
        lock (_registryGate)
        {
            if (!Volatile.Read(ref _services).TryGetValue(contract, out var service) ||
                service.Module is not { } module || !module.SuppliesAssembly(assembly) || !service.AcceptsCalls)
                throw new InvalidOperationException("The specified Assembly is not this contract's current implementation.");
            return service.VersionTarget;
        }
    }

    // Under the registration gate: no new Bind can select the retiring group.
    // Separate scalar notices from physical module cleanup and send outside it.
    private List<ServerConnectionState>? SealPreparedBindings(SharpLinkDynamicModule module)
    {
        var target = new VersionTarget(module.VersionRegistration, module.VersionPublication);
        List<ServerConnectionState>? workers = null;
        foreach (var connection in _connectionRegistry.SnapshotActive())
        {
            if (connection.PreparedBindings.Seal(target))
                (workers ??= []).Add(connection);
        }
        return workers;
    }

    private void PublishBindingRetirement(List<ServerConnectionState>? workers)
    {
        if (workers is null)
            return;
        foreach (var connection in workers)
            TrackFrameworkTask(PublishBindingRetirementAsync(connection), "NStudyBindingInvalidation");
    }

    private async Task PublishBindingRetirementAsync(ServerConnectionState connection)
    {
        var tokens = new long[ContractBindingWire.BindingLimit];
        try
        {
            while (true)
            {
                var count = connection.PreparedBindings.TakeInvalidated(tokens);
                if (count == 0)
                    return;
                using var timer = new CancellationTokenSource(TimeSpan.FromSeconds(5), _runtimeContext.TimeProvider);
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(connection.ConnectionToken, timer.Token);
                budget.Token.ThrowIfCancellationRequested();
                await connection.Session.SendBindingInvalidationsAsync(tokens.AsMemory(0, count), budget.Token)
                    .ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (connection.ConnectionToken.IsCancellationRequested)
        {
            // Termination already owns this peer.
        }
        catch (Exception error)
        {
            // A notice with uncertain emission is scoped to this physical peer.
            connection.Session.NotifyDisconnected(error);
            throw;
        }
    }
}

// Release and control use the actual receive loop. The dispatch continuation can
// return its exact physical read on another thread. The lock guards only these
// bounded scalar changes; existing user work is always outside it.
internal sealed class ServerPreparedBindings
{
    private const int InitialSlotCount = 4;
    private readonly Lock _gate = new();
    private Slot[]? _slots;
    // One open bit per protocol slot (64). Mutations hold _gate; an exact Use
    // can read the published bits because it pins its index until Return.
    private ulong _openSlots;
    private ulong _operation;
    private bool _publishingInvalidations;
    private bool _closed;

    private struct Slot
    {
        internal SharpLinkServer.QueuedServiceSelection Service;
        internal VersionTarget Target;
        internal uint Incarnation;
        internal uint PendingInvalidation;
        internal int Users;
        internal bool Occupied;
    }

    internal void ObserveOperation(ulong operation)
    {
        if (operation <= _operation)
            throw RpcSession.InvalidContractBindingFrame("Private Bind operation did not advance.");
        _operation = operation;
    }

    internal bool TryInstall(ServiceRegistration service, out long bindingId)
    {
        lock (_gate)
        {
            if (_closed)
            {
                bindingId = 0;
                return false;
            }
            var slots = _slots ??= new Slot[Math.Min(InitialSlotCount, ContractBindingWire.BindingLimit)];
            var index = 0;
            while (index < slots.Length && (slots[index].Occupied || slots[index].Incarnation == uint.MaxValue))
                index++;
            if (index == slots.Length)
            {
                if (index == ContractBindingWire.BindingLimit)
                {
                    bindingId = 0;
                    return false;
                }

                // Preserve both the gated bookkeeping and the immutable service
                // selection of every borrowed slot at its original index.
                var expanded = new Slot[Math.Min(index * 2, ContractBindingWire.BindingLimit)];
                slots.AsSpan().CopyTo(expanded);
                Volatile.Write(ref _slots, expanded);
                slots = expanded;
            }

            ref var entry = ref slots[index];
            entry.Service = new(service);
            entry.Target = service.VersionTarget;
            entry.Occupied = true;
            entry.Incarnation++;
            bindingId = ContractBindingWire.BindingId(index, entry.Incarnation);
            Volatile.Write(ref _openSlots, _openSlots | SlotBit(index));
            return true;
        }
    }

    internal bool TryResolve(long bindingId, out ServiceRegistration service)
    {
        lock (_gate)
        {
            if (TryFind(bindingId, out var index) && IsOpenUnderGate(index))
                return _slots![index].Service.TryGetService(out service);
        }
        service = null!;
        return false;
    }

    internal bool TryBorrow(long bindingId, out ServiceRegistration service, out Use use)
    {
        lock (_gate)
        {
            if (TryFind(bindingId, out var index))
            {
                ref var entry = ref _slots![index];
                if (IsOpenUnderGate(index) && entry.Service.TryGetService(out service))
                {
                    checked { entry.Users++; }
                    use = new(this, bindingId);
                    return true;
                }
            }
        }
        service = null!;
        use = default;
        return false;
    }

    internal SharpLinkServer.DispatchPreparation BorrowDispatch(long bindingId, long method, out Use use)
    {
        if (!TryBorrow(bindingId, out var registration, out use))
            return default;

        var hasMethod = registration.TryGetPreparedMethod(method, out var facts);
        return new(facts, registration.ModuleCancellation, IsBound: true, registration.AcceptsCalls, hasMethod);
    }

    internal void Release(long bindingId)
    {
        lock (_gate)
        {
            if (!TryFind(bindingId, out var index))
                return;
            Volatile.Write(ref _openSlots, _openSlots & ~SlotBit(index));
            ReclaimRetiredIfIdle(ref _slots![index]);
        }
    }

    internal void Close()
    {
        lock (_gate)
        {
            _closed = true;
            Volatile.Write(ref _openSlots, 0);
            if (_slots is not { } slots)
                return;
            foreach (ref var entry in slots.AsSpan())
            {
                // The closed peer cannot consume new invalidations. Physical borrowers
                // still return their exact original slot through Return.
                entry.PendingInvalidation = 0;
                ReclaimRetiredIfIdle(ref entry);
            }
        }
    }

    // The current worker, if any, also owns future notices. Keep at most the
    // newest retired incarnation of each slot, even when that slot is reused.
    internal bool Seal(VersionTarget target)
    {
        lock (_gate)
        {
            if (_slots is not { } slots)
                return false;
            var open = _openSlots;
            for (var index = 0; index < slots.Length; index++)
            {
                ref var entry = ref slots[index];
                var bit = SlotBit(index);
                if ((open & bit) == 0 || entry.Target != target)
                    continue;
                open &= ~bit;
                entry.PendingInvalidation = entry.Incarnation;
                ReclaimRetiredIfIdle(ref entry);
            }
            if (open == _openSlots)
                return false;
            Volatile.Write(ref _openSlots, open);
            if (_publishingInvalidations)
                return false;
            return _publishingInvalidations = true;
        }
    }

    internal int TakeInvalidated(Span<long> tokens)
    {
        lock (_gate)
        {
            var count = 0;
            var slots = _slots!;
            for (var i = 0; i < slots.Length; i++)
            {
                ref var entry = ref slots[i];
                if (entry.PendingInvalidation == 0)
                    continue;
                tokens[count++] = ContractBindingWire.BindingId(i, entry.PendingInvalidation);
                entry.PendingInvalidation = 0;
            }
            if (count == 0)
                _publishingInvalidations = false;
            return count;
        }
    }

    internal bool IsRetired(long token)
    {
        lock (_gate)
        {
            var index = ContractBindingWire.SlotIndex(token);
            var incarnation = ContractBindingWire.Incarnation(token);
            return incarnation != 0 && _slots is { } slots && (uint)index < (uint)slots.Length &&
                (incarnation < slots[index].Incarnation ||
                 incarnation == slots[index].Incarnation && !IsOpenUnderGate(index));
        }
    }

    private static ulong SlotBit(int index) => 1UL << index;

    private bool IsOpenUnderGate(int index) => (_openSlots & SlotBit(index)) != 0;

    private bool CanPrepareDispatch(long bindingId)
        => (Volatile.Read(ref _openSlots) & SlotBit(ContractBindingWire.SlotIndex(bindingId))) != 0;

    private bool TryEnterExecution(long bindingId, bool isStream, out ServiceRegistration registration,
        out SharpLinkDynamicModuleLease lease)
    {
        lease = default;
        // A physical Use pins this incarnation and its service selection through Return.
        // Growth only copies that selection. For a static service the open-bit read is
        // the admission point, ordered against Release, Seal and Close; there is no lease.
        var slots = Volatile.Read(ref _slots)!;
        if (slots[ContractBindingWire.SlotIndex(bindingId)].Service.StaticService is { } staticService)
        {
            registration = CanPrepareDispatch(bindingId) ? staticService : null!;
            return registration is not null;
        }

        lock (_gate)
        {
            if (TryFind(bindingId, out var index))
            {
                ref var slot = ref _slots![index];
                if (IsOpenUnderGate(index) && slot.Users != 0 && slot.Service.TryGetService(out registration))
                {
                    // Release/Close are ordered by this table gate. Registry retirement
                    // closes the module's admission before it seals the slots. Resolve and
                    // acquire together so both conditions are true at one point.
                    // No service activation, Codec or application callback runs here.
                    if (registration.Module is not { } module || module.TryAcquire(isStream, out lease))
                        return true;
                }
            }
        }
        registration = null!;
        return false;
    }

    private RpcMetricIdentity? GetMetricIdentity(long bindingId, int executorSlot)
    {
        // Unobserved rejections do not need to resolve the borrowed binding. StartServerCall
        // checks again, so a listener racing this check can still observe descriptor-only tags.
        if (!SharpLinkTelemetry.ServerCallsEnabled)
            return null;

        // Only used for rejection telemetry before execution entry. A live Use pins
        // this exact incarnation, even after retirement. Do not revive or enter it.
        lock (_gate)
        {
            if (TryFind(bindingId, out var index) && _slots![index].Users != 0 &&
                _slots[index].Service.TryGetService(out var registration))
                return registration.GetPreparedMethodMetricIdentity(executorSlot);
        }
        return null;
    }

    private void Return(long bindingId)
    {
        lock (_gate)
        {
            if (!TryFind(bindingId, out var index) || _slots![index].Users <= 0)
                throw new InvalidOperationException("The exact N-study binding use was returned without an owner.");
            ref var entry = ref _slots[index];
            entry.Users--;
            if (!IsOpenUnderGate(index))
                ReclaimRetiredIfIdle(ref entry);
        }
    }

    private bool TryFind(long bindingId, out int index)
    {
        index = ContractBindingWire.SlotIndex(bindingId);
        return _slots is { } slots && (uint)index < (uint)slots.Length &&
               slots[index].Occupied && slots[index].Incarnation == ContractBindingWire.Incarnation(bindingId);
    }

    private static void ReclaimRetiredIfIdle(ref Slot entry)
    {
        if (entry.Users == 0)
        {
            entry.Service = default;
            entry.Target = default;
            entry.Occupied = false;
        }
    }

    internal (int Open, int Retiring, int Users) Snapshot()
    {
        lock (_gate)
        {
            var open = 0;
            var retiring = 0;
            var users = 0;
            if (_slots is { } slots)
            {
                for (var index = 0; index < slots.Length; index++)
                {
                    ref var slot = ref slots[index];
                    if (IsOpenUnderGate(index)) open++;
                    else if (slot.Occupied) retiring++;
                    users += slot.Users;
                }
            }
            return (open, retiring, users);
        }
    }

    internal bool HasOpenTarget(VersionTarget target)
    {
        lock (_gate)
        {
            if (_slots is { } slots)
            {
                for (var index = 0; index < slots.Length; index++)
                    if (IsOpenUnderGate(index) && slots[index].Target == target)
                        return true;
            }
            return false;
        }
    }

    // Only DispatchRequestAsync owns Return. Its dispatch shares this Use only
    // until that return, so no valid preparation can read a reused slot index.
    // Preparation can reject early; exact TryEnterExecution still admits business.
    internal readonly struct Use(ServerPreparedBindings owner, long bindingId) : IDisposable
    {
        internal bool CanPrepareDispatch() => owner?.CanPrepareDispatch(bindingId) == true;
        internal RpcMetricIdentity? GetMetricIdentity(int executorSlot) => owner?.GetMetricIdentity(bindingId, executorSlot);
        internal bool TryEnterExecution(bool isStream, out ServiceRegistration registration,
            out SharpLinkDynamicModuleLease lease)
        {
            registration = null!;
            lease = default;
            return owner is not null && owner.TryEnterExecution(bindingId, isStream, out registration, out lease);
        }
        public void Dispose() => owner?.Return(bindingId);
    }
}
