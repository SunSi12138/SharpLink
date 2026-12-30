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
        session.EnsureServerBindingControl();
        var table = connection.PreparedBindings;
        table.ObserveOperation(operation);

        // Validate every operation, including one already in flight when
        // GoAway won. Never consult application policy for a draining peer.
        ContractBindAck ack = new(ContractBindStatus.Unavailable, bind.Contract, bind.Hash,
            ReadVersionSessionAuthority(connection), 0, default);
        if (CanGrant())
        {
            var choice = ChooseCanaryBinding(connection, bind, bind.Methods);
            var capacity = session.NormalFramePayloadCapacity;
            lock (_registryGate)
                ack = SelectContractBindingLocked(connection, bind, bind.Methods, choice, capacity);
        }

        // Never hold a send ticket across registry selection or user callbacks.
        using var timer = new CancellationTokenSource(RpcSession.ContractBindingTimeout, _runtimeContext.TimeProvider);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct, timer.Token);
        if (!session.TryBeginServerControlReply(ContractBindingWire.BindAck))
        {
            if (ack.Status == ContractBindStatus.Bound)
                table.Release(ack.BindingId);
            return;
        }
        try
        {
            if (ack.Status == ContractBindStatus.Bound && !CanGrant())
            {
                table.Release(ack.BindingId);
                ack = new(ContractBindStatus.Unavailable, bind.Contract, bind.Hash, ack.Authority, 0, default);
            }
            await session.SendContractBindAckAsync(operation, ack, budget.Token).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            // Cancellation can abandon an already queued write. Stop the pump
            // before releasing GoAway if this flush has no confirmed outcome.
            session.NotifyDisconnected(error);
            throw;
        }
        finally
        {
            session.EndServerControlReply(ContractBindingWire.BindAck);
        }

        bool CanGrant() => CurrentState == ServerState.Running &&
            connection.LifecycleState == ServerConnectionLifecycleState.Ready && session.CanAcceptCalls;
    }

    // Both handshake and cold binding use the same registry cut, including the
    // exact generation gate. No I/O or user code runs while holding the gate.
    private ContractBindAck SelectContractBindingLocked(ServerConnectionState connection, ContractBind bind,
        ReadOnlySpan<HandshakeMethod> methods, BindingPolicy? choice, int receiptCapacity = int.MaxValue)
    {
        ContractBindAck ack = new(ContractBindStatus.Unavailable, bind.Contract, bind.Hash,
            ReadVersionSessionAuthority(connection), 0, default);
        if (CurrentState != ServerState.Running ||
            connection.LifecycleState is not (ServerConnectionLifecycleState.Handshaking or ServerConnectionLifecycleState.Ready))
            return ack;
        if (choice is not null && bind.Expected == default && _bindingPolicies is { } policies &&
            policies.TryGetValue(bind.Contract, out var active) && ReferenceEquals(choice, active))
            bind = bind with { Expected = choice.Target };
        if (!TryResolveGenerationLocked(bind, out var service, methods))
            return ack with { Status = ContractBindStatus.Missing };
        if (connection.PortableOnly && !service.IsPortableContract)
            return ack with { Status = ContractBindStatus.Incompatible };
        if (bind.RequireRegisteredFingerprint && service.RegisteredContractFingerprint != bind.Hash)
            return ack with { Status = ContractBindStatus.Incompatible };
        if (!service.IsHandshakeCompatible(methods, service.AcceptsGenerationFingerprint(bind.Hash)))
            return ack with { Status = ContractBindStatus.Incompatible };
        var target = service.VersionTarget;
        if (bind.Expected != default && bind.Expected != target)
            return ack with { Status = ContractBindStatus.Superseded };
        if (!service.AcceptsCalls || !connection.Session.MayBindVersionTarget(target))
            return ack;
        var requested = methods.IsEmpty ? service.GetPreviousMethods(bind.Hash) : null;
        if (!methods.IsEmpty && methods.Length < service.PreparedMethods.Count)
        {
            requested = new(methods.Length);
            foreach (var method in methods)
                requested.Add(method.MethodId);
        }
        // The control-lane handshake checks its entire envelope separately.
        // Never install a cold grant that cannot fit even an empty send queue.
        if (ContractBindingWire.AckBytes + (long)(requested?.Count ?? service.PreparedMethods.Count) *
                ContractBindingWire.MethodRouteBytes > receiptCapacity)
            return ack with { Status = ContractBindStatus.Full };

        return connection.PreparedBindings.TryInstall(service, out var token, out var routes, requested)
            ? ack with { Status = ContractBindStatus.Bound, Target = target, BindingId = token, Routes = routes }
            : ack with { Status = ContractBindStatus.Full };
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
    private List<ServerConnectionState>? SealPreparedBindings(SharpLinkDynamicModule module,
        List<Task>? canaryDrains = null)
    {
        var target = new VersionTarget(module.VersionRegistration, module.VersionPublication);
        List<ServerConnectionState>? workers = null;
        foreach (var connection in _connectionRegistry.SnapshotActive())
        {
            if (connection.PreparedBindings.Seal(target, canaryDrains))
                (workers ??= []).Add(connection);
        }
        return workers;
    }

    private void PublishBindingRetirement(List<ServerConnectionState>? workers)
    {
        if (workers is null)
            return;
        foreach (var connection in workers)
        {
            Interlocked.Exchange(ref connection.PendingBindingRetirement, 1);
            FlushDeferredInvalidations(connection);
        }
    }

    // A rejected bootstrap can enter Draining before its GoAway is sent.
    // Leave the ticket pending until the initial manifest is queued. Either
    // the successful bootstrap or the retiring publisher will take it.
    private void FlushDeferredInvalidations(ServerConnectionState connection)
    {
        if (connection.LifecycleState is ServerConnectionLifecycleState.Ready or ServerConnectionLifecycleState.Draining &&
            connection.Session.NegotiatedOptions is { } options &&
            ((options.Capabilities & ProtocolV2Capabilities.ContractManifest) == 0 || connection.BootstrapManifestGeneration >= 0) &&
            Interlocked.Exchange(ref connection.PendingBindingRetirement, 0) != 0)
            TrackFrameworkTask(PublishBindingRetirementAsync(connection), "BindingInvalidation");
    }

    private async Task PublishBindingRetirementAsync(ServerConnectionState connection)
    {
        var tokens = new long[Math.Min(ContractBindingWire.BindingLimit,
            connection.Session.NegotiatedMaxFramePayloadBytes / sizeof(long))];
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
        // A failed flush can carry its own transport error even when a clean disconnect
        // won publication. Only suppress a close with no underlying fault on either path.
        catch (SharpLinkException error) when (!connection.Session.IsConnected &&
            error.InnerException is null &&
            connection.Session.PublishedFailure is null or SharpLinkException { Code: SharpLinkErrorCode.ConnectionClosed, InnerException: null } &&
            (error.Code == SharpLinkErrorCode.ConnectionClosed ||
             error is OutboundFramePhaseException { Phase: RpcSessionProtocolPhase.Stopping or RpcSessionProtocolPhase.Terminal } ||
             error is SharpLinkProtocolViolationException { Reason: ProtocolViolationReason.ProtocolState } &&
             connection.Session.ProtocolPhase is RpcSessionProtocolPhase.Stopping or RpcSessionProtocolPhase.Terminal))
        {
            // The physical terminal can win before the connection token is cancelled,
            // during the phase check, frame preparation or flush. Its grants are gone.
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
    private const int InitialSlotCount = 1;
    private readonly Lock _gate = new();
    private Slot[]? _slots;
    // A Use pins its binding index until Return, so static admission can read its
    // open bit without holding the table gate even while the slot array grows.
    // Keep the first word at a stable address. Growing the binding table must
    // never copy a live bit away from a concurrent static admission reader.
    private ulong _openSlots;
    private ulong[]? _additionalOpenSlots;
    private RpcRouteTable<MethodTarget>? _routes;
    private readonly int _maxMethodRoutes;
    private const int RetirementPageShift = 9;
    private const int RetirementPageSize = 1 << RetirementPageShift;
    private ulong[]?[]? _retiredGenerations;

    internal ServerPreparedBindings() : this(ContractBindingWire.MaxMethodRoutes) { }

    internal ServerPreparedBindings(int maxMethodRoutes)
    {
        if (maxMethodRoutes < 1 || maxMethodRoutes > RpcRouteId.MaxSlotIndex)
            throw new ArgumentOutOfRangeException(nameof(maxMethodRoutes));
        _maxMethodRoutes = maxMethodRoutes;
    }

    // The binding owns the retirement chain. The wire receipt can be collected
    // immediately after encoding. No target points back to a collectible registration.
    private sealed class MethodTarget(long bindingId, int executorSlot, MethodTarget? previous)
    {
        internal readonly long BindingId = bindingId;
        internal readonly int ExecutorSlot = executorSlot;
        internal readonly MethodTarget? Previous = previous;
        internal RpcRouteId Route;
    }
    private ulong _operation;
    private bool _publishingInvalidations;
    private bool _closed;

    private struct Slot
    {
        internal SharpLinkServer.QueuedServiceSelection Service;
        internal VersionTarget Target;
        internal uint Incarnation;
        internal uint PendingInvalidation;
        internal MethodTarget? LastRoute;
        internal int Users;
        internal bool Occupied;
        internal bool FullMethodSet;
        // Only a retiring grant needs a waiter. Existing physical
        // borrowers pin the slot until Return, without a queued module lease.
        internal TaskCompletionSource? BorrowersDrained;

        internal void EndBorrowerDrain()
        {
            BorrowersDrained?.TrySetResult();
            BorrowersDrained = null;
        }
    }

    internal void ObserveOperation(ulong operation)
    {
        if (operation <= _operation)
            throw RpcSession.InvalidContractBindingFrame("Private Bind operation did not advance.");
        _operation = operation;
    }

    internal bool TryInstall(ServiceRegistration service, out long bindingId)
        => TryInstall(service, out bindingId, out _);

    internal bool TryInstall(ServiceRegistration service, out long bindingId, out RpcMethodRoute[] routes,
        IReadOnlySet<long>? requested = null)
    {
        routes = [];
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
                if (index == 64)
                    _additionalOpenSlots = new ulong[(ContractBindingWire.BindingLimit - 1) / 64];
                Volatile.Write(ref _slots, expanded);
                slots = expanded;
            }

            ref var entry = ref slots[index];
            bindingId = ContractBindingWire.BindingId(index, entry.Incarnation + 1);
            var methods = service.PreparedMethods;
            // Restrict a piggybacked grant before allocating any slots. A newer
            // service may expose many more methods than the dialer declared.
            var count = requested?.Count ?? methods.Count;
            if (count > ContractBindingWire.MaxMethodRoutes ||
                count > _maxMethodRoutes - (_routes?.ActiveRouteCount ?? 0))
            {
                bindingId = 0;
                return false;
            }
            MethodTarget? lastRoute = null;
            if (count > 0)
            {
                routes = new RpcMethodRoute[count];
                var table = _routes ??= new RpcRouteTable<MethodTarget>((uint)_maxMethodRoutes);
                var allocated = 0;
                try
                {
                    if (requested is null)
                    {
                        foreach (var (method, executorSlot) in methods)
                        {
                            var target = new MethodTarget(bindingId, executorSlot, lastRoute);
                            target.Route = table.Allocate(target);
                            lastRoute = target;
                            routes[allocated++] = new(method, target.Route);
                        }
                    }
                    else
                    {
                        foreach (var method in requested)
                        {
                            var target = new MethodTarget(bindingId, methods[method], lastRoute);
                            target.Route = table.Allocate(target);
                            lastRoute = target;
                            routes[allocated++] = new(method, target.Route);
                        }
                    }
                }
                catch
                {
                    for (var target = lastRoute; target is not null; target = target.Previous)
                        table.TryRelease(target.Route);
                    throw;
                }
            }
            entry.Service = new(service);
            entry.Target = service.VersionTarget;
            entry.LastRoute = lastRoute;
            entry.FullMethodSet = count == methods.Count;
            entry.Occupied = true;
            entry.Incarnation++;
            ref var word = ref OpenWord(index);
            Volatile.Write(ref word, word | SlotBit(index));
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

    // The short table lease is converted into the existing exact binding Use
    // under the same gate as retirement. That Use owns dispatch through admission,
    // cancellation, async continuations and stream completion, even after slot reuse.
    internal SharpLinkServer.DispatchPreparation BorrowDispatch(RpcRouteId id, out Use use)
    {
        use = default;
        lock (_gate)
        {
            if (_routes is null || !_routes.TryEnterDispatch(id, out var target, out var lease))
                return default;
            using (lease)
            {
                if (target is null || !TryFind(target.BindingId, out var index) || !IsOpenUnderGate(index))
                    return default;
                ref var entry = ref _slots![index];
                if (!entry.Service.TryGetService(out var registration))
                    return default;
                checked { entry.Users++; }
                use = new(this, target.BindingId);
                return new(registration.ForDispatch(target.ExecutorSlot), registration.ModuleCancellation,
                    IsBound: true, registration.AcceptsCalls, HasMethod: true);
            }
        }
    }

    internal bool IsRetired(RpcRouteId id)
    {
        if (!id.IsValid)
            return false;
        var slot = (int)id.SlotIndex - 1;
        var pageIndex = slot >> RetirementPageShift;
        var offset = slot & (RetirementPageSize - 1);
        lock (_gate)
            return _retiredGenerations is { } pages && pageIndex < pages.Length &&
                pages[pageIndex] is { } page && offset < page.Length && id.Generation <= page[offset];
    }

    // Keep exact high-water marks across reuse, even when the route table empties.
    // Retiring one high slot must not materialize every lower generation counter.
    private void RecordRetirementLocked(RpcRouteId id)
    {
        var slot = (int)id.SlotIndex - 1;
        var pageIndex = slot >> RetirementPageShift;
        var offset = slot & (RetirementPageSize - 1);
        if (_retiredGenerations is null || pageIndex >= _retiredGenerations.Length)
        {
            var maxPages = ((_maxMethodRoutes - 1) >> RetirementPageShift) + 1;
            var capacity = Math.Max(pageIndex + 1, (_retiredGenerations?.Length ?? 0) * 2);
            Array.Resize(ref _retiredGenerations, Math.Min(maxPages, capacity));
        }
        ref var page = ref _retiredGenerations[pageIndex];
        if (page is null || offset >= page.Length)
        {
            var capacity = Math.Max(offset + 1, (page?.Length ?? 2) * 2);
            Array.Resize(ref page, Math.Min(RetirementPageSize, capacity));
        }
        page[offset] = id.Generation;
    }

    private void CloseSlot(int index)
    {
        ref var word = ref OpenWord(index);
        Volatile.Write(ref word, word & ~SlotBit(index));
        ref var entry = ref _slots![index];
        while (entry.LastRoute is { } route)
        {
            var id = route.Route;
            RecordRetirementLocked(id);
            // All method lookups and lease returns occur inside _gate.
            if (!_routes!.TryRelease(id))
                throw new InvalidOperationException("A retiring method route still has a pending lookup.");
            entry.LastRoute = route.Previous;
        }
        ReclaimRetiredIfIdle(ref entry);
    }

    internal SharpLinkServer.DispatchPreparation BorrowDispatch(long bindingId, long method, out Use use)
    {
        if (!TryBorrow(bindingId, out var registration, out use))
            return default;

        var hasMethod = registration.TryGetPreparedMethod(method, out var facts);
        return new(facts, registration.ModuleCancellation, IsBound: true, registration.AcceptsCalls, hasMethod);
    }

    internal void Release(long bindingId, SharpLinkDynamicModule? survivor = null, bool allowRefresh = false)
    {
        lock (_gate)
        {
            if (!TryFind(bindingId, out var index) || !IsOpenUnderGate(index))
                return;
            var slots = _slots!;
            ref var entry = ref slots[index];
            if ((survivor is not null || allowRefresh) && entry.Users != 0 &&
                entry.LastRoute is not null && entry.Service.TryGetService(out var service))
            {
                for (var i = 0; i < slots.Length; i++)
                {
                    if (i == index || !IsOpenUnderGate(i) || !slots[i].Service.TryGetService(out var other))
                        continue;
                    // A schema refresh can replace a subset on the same service.
                    // Executor slots are comparable only within that registration.
                    if (allowRefresh && ReferenceEquals(service, other) && CoversMethods(in entry, in slots[i]) ||
                        survivor is not null && ReferenceEquals(other.Module, survivor) &&
                        other.GenerationContractId == service.GenerationContractId)
                    {
                        entry.BorrowersDrained = new(TaskCreationOptions.RunContinuationsAsynchronously);
                        break;
                    }
                }
            }
            CloseSlot(index);
        }
    }

    private static bool CoversMethods(in Slot prior, in Slot next)
    {
        if (next.FullMethodSet)
            return true;
        if (prior.FullMethodSet)
            return false;
        var available = new HashSet<int>();
        for (var route = next.LastRoute; route is not null; route = route.Previous)
            available.Add(route.ExecutorSlot);
        for (var route = prior.LastRoute; route is not null; route = route.Previous)
            if (!available.Contains(route.ExecutorSlot))
                return false;
        return true;
    }

    internal void Close()
    {
        lock (_gate)
        {
            _closed = true;
            Volatile.Write(ref _openSlots, 0);
            if (_additionalOpenSlots is { } additional)
                for (var i = 0; i < additional.Length; i++)
                    Volatile.Write(ref additional[i], 0);
            _routes?.ClearAll();
            _routes = null;
            _retiredGenerations = null;
            if (_slots is not { } slots)
                return;
            foreach (ref var entry in slots.AsSpan())
            {
                // The closed peer cannot consume new invalidations. Physical borrowers
                // still return their exact original slot through Return.
                entry.PendingInvalidation = 0;
                entry.EndBorrowerDrain();
                entry.LastRoute = null;
                ReclaimRetiredIfIdle(ref entry);
            }
        }
    }

    // The current worker, if any, also owns future notices. Keep at most the
    // newest retired incarnation of each slot, even when that slot is reused.
    internal bool Seal(VersionTarget target, List<Task>? canaryDrains = null)
    {
        lock (_gate)
        {
            if (_slots is not { } slots)
                return false;
            var changed = false;
            for (var index = 0; index < slots.Length; index++)
            {
                ref var entry = ref slots[index];
                if (entry.Target != target)
                    continue;
                var open = IsOpenUnderGate(index);
                // The client's ordered Release may already have closed this
                // slot or may still be in flight. Join the same borrowers in
                // either order. A previously revoked use must never reopen.
                if (canaryDrains is not null && entry.Users != 0 &&
                    (open || entry.BorrowersDrained is not null))
                {
                    entry.BorrowersDrained ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
                    canaryDrains.Add(entry.BorrowersDrained.Task);
                }
                else
                    entry.EndBorrowerDrain();
                if (!open)
                    continue;
                changed = true;
                entry.PendingInvalidation = entry.Incarnation;
                CloseSlot(index);
            }
            if (!changed || _publishingInvalidations)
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
            for (var i = 0; i < slots.Length && count < tokens.Length; i++)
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

    private static ulong SlotBit(int index) => 1UL << (index & 63);

    private ref ulong OpenWord(int index)
        => ref (index < 64 ? ref _openSlots : ref _additionalOpenSlots![(index >> 6) - 1]);

    private bool IsOpenUnderGate(int index) => (OpenWord(index) & SlotBit(index)) != 0;

    private bool CanPrepareDispatch(long bindingId)
    {
        var index = ContractBindingWire.SlotIndex(bindingId);
        return (Volatile.Read(ref OpenWord(index)) & SlotBit(index)) != 0 || CanDrainBorrowers(bindingId);
    }

    private bool CanDrainBorrowers(long bindingId)
    {
        lock (_gate)
            return TryFind(bindingId, out var index) && _slots![index].BorrowersDrained is not null;
    }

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
                if ((IsOpenUnderGate(index) || slot.BorrowersDrained is not null) && slot.Users != 0 &&
                    slot.Service.TryGetService(out registration))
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
            entry.EndBorrowerDrain();
            entry.Occupied = false;
        }
    }

    internal (int Open, int Retiring, int Users) Snapshot(long? contractId = null)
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
                    if (contractId is { } id && (!slot.Occupied ||
                        !slot.Service.TryGetService(out var service) || service.GenerationContractId != id))
                        continue;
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
