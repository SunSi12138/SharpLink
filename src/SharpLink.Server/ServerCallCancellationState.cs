namespace SharpLink.Server;

internal enum ServerCallCancellationReason : byte
{
    None,
    RemoteCancel,
    ConsumerAbandoned,
    DeadlineExceeded,
    ModuleDraining,
    ServerStopping,
    ConnectionClosed,
    AdmissionResourceExhausted,
    PreAdmissionStreamResourceExhausted,
    Completed
}

/// <summary>
/// An immutable lookup/snapshot lease that binds a pooled call state to one request generation.
/// </summary>
internal readonly struct ServerCallCancellationLease
{
    private readonly ServerCallCancellationState? _state;

    internal ServerCallCancellationLease(
        ServerCallCancellationState state,
        long requestId,
        long generation)
    {
        _state = state ?? throw new ArgumentNullException(nameof(state));
        RequestId = requestId;
        Generation = generation;
    }

    internal long RequestId { get; }

    internal long Generation { get; }

    internal StreamTerminalOwner TerminalOwner => new(State.StreamOwnerId, Generation);

    internal ServerCallCancellationState State
        => _state ?? throw new InvalidOperationException("The server call cancellation lease is empty.");

    internal bool TryAcquire()
        => _state?.TryAcquire(RequestId, Generation) == true;

    internal void ReleaseUse() => State.ReleaseUse();
}

/// <summary>
/// Owns cancellation, deadline timing and terminal-response eligibility for one server invocation.
/// The first terminal source wins and all later sources become no-ops.
/// </summary>
internal sealed partial class ServerCallCancellationState : IDisposable
{
    private const int MaxRetained = 4096;
    private const int ShardCount = 8;
    private const int ShardMask = ShardCount - 1;
    private const int ShardCapacity = MaxRetained / ShardCount;
    private static readonly RetainedShard[] PoolShards =
        [new(), new(), new(), new(), new(), new(), new(), new()];
    private static readonly object DecodedBytesClaimingSentinel = new();
    private static Action<ServerCallCancellationState>? s_beforeRequestActivationForTests;
    private static long s_nextStreamOwnerId;

    private readonly Lock _lifetimeGate = new();
    private readonly Lock _terminalGate = new();
    private CancellationTokenSource? _invocationCancellation;
    private IDeferredAdmissionCancellation? _deferredAdmissionCancellation;
    private CancellationTokenRegistration _serverStoppingRegistration;
    private CancellationTokenRegistration _connectionClosedRegistration;
    private CancellationTokenRegistration _moduleDrainingRegistration;
    private int _reason;
    private int _abandonedRecorded;
    private int _moduleDrainResponseClaimed;
    private bool _disposeRequested;
    private int _externalUsers;
    private long _leaseGeneration;
    private AdmissionProgram? _admissionProgramUse;
    private object? _admissionPermit;
    private SharpLinkDynamicModuleLease _executionLease;
    private SharpLinkBufferWriterPool? _payloadPool;
    private IRpcByteBufferWriter? _payloadOwner;
    private object? _decodedBytesOwner;
    private long _decodedBytes;
    private ServerGeneratedInputOwner? _generatedInputs;
    // Only the physical response dispatcher transfers, completes and clears this scope.
    // Cancellation callbacks and external leases never touch it.
    private SharpLinkTelemetry.CallScope _deferredMetrics;
    private int _earlyInputStreamCount;
    private TimeProvider? _timeProvider;

    private ServerCallCancellationState()
    {
    }

    public long RequestId { get; private set; }
    internal long StreamOwnerId { get; } = Interlocked.Increment(ref s_nextStreamOwnerId);

    public RpcDeadline Deadline { get; private set; }

    public CancellationToken InvocationToken
        => _invocationCancellation?.Token ?? CancellationToken.None;

    // No consumer of the current token exists before queue reservation. The
    // new source belongs to this generation only and follows normal cleanup.
    internal CancellationToken BeginDeferredAdmissionCancellation()
    {
        lock (_terminalGate)
        {
            if (_invocationCancellation is { } existing)
                return existing.Token;

            var source = new CancellationTokenSource();
            if (Reason != ServerCallCancellationReason.None)
                source.Cancel(); // No waiter can have registered yet.
            _invocationCancellation = source;
            return source.Token;
        }
    }

    internal bool TryAttachDeferredAdmissionCancellation(IDeferredAdmissionCancellation waitCancellation)
    {
        lock (_terminalGate)
        {
            if (Reason != ServerCallCancellationReason.None)
                return false;

            System.Diagnostics.Debug.Assert(_deferredAdmissionCancellation is null);
            _deferredAdmissionCancellation = waitCancellation;
            return true;
        }
    }

    internal bool TryDetachDeferredAdmissionCancellation(IDeferredAdmissionCancellation waitCancellation)
    {
        lock (_terminalGate)
        {
            if (!ReferenceEquals(_deferredAdmissionCancellation, waitCancellation))
                return false;

            _deferredAdmissionCancellation = null;
            return true;
        }
    }

    public ServerCallCancellationReason Reason
        => (ServerCallCancellationReason)Volatile.Read(ref _reason);

    public bool IsAbandoned => Reason is not (ServerCallCancellationReason.None or ServerCallCancellationReason.Completed);

    internal bool HasPayloadOwnerForDiagnostics => Volatile.Read(ref _payloadOwner) is not null;

    // Read under this generation's acquired call lease. Dynamic execution attaches
    // before admission to user code and cannot detach while the call is pinned.
    internal bool HasDynamicExecutionLease => _executionLease.IsAcquired;

    internal static Action<ServerCallCancellationState>? BeforeRequestActivationForTests
    {
        get => Volatile.Read(ref s_beforeRequestActivationForTests);
        set => Volatile.Write(ref s_beforeRequestActivationForTests, value);
    }

    public static ServerCallCancellationState Rent(
        long requestId,
        RpcDeadline deadline,
        TimeProvider timeProvider,
        CancellationToken connectionClosedToken,
        CancellationToken serverStoppingToken,
        bool supportsCooperativeCancellation)
        => Rent(
            requestId,
            deadline,
            timeProvider,
            connectionClosedToken,
            serverStoppingToken,
            CancellationToken.None,
            supportsCooperativeCancellation);

    public static ServerCallCancellationState Rent(
        long requestId,
        RpcDeadline deadline,
        TimeProvider timeProvider,
        CancellationToken connectionClosedToken,
        CancellationToken serverStoppingToken,
        CancellationToken moduleDrainingToken,
        bool supportsCooperativeCancellation)
    {
        var state = TakeRetained() ?? new ServerCallCancellationState();

        _ = Interlocked.Increment(ref state._leaseGeneration);
        state.RequestId = requestId;
        state.Deadline = deadline;
        state._timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        state._reason = (int)ServerCallCancellationReason.None;
        state._abandonedRecorded = 0;
        state._moduleDrainResponseClaimed = 0;
        state._admissionProgramUse = null;
        state._admissionPermit = null;
        state._payloadPool = null;
        state._payloadOwner = null;
        state._decodedBytesOwner = null;
        state._decodedBytes = 0;
        state._disposeRequested = false;
        state._externalUsers = 0;
        state._detachedResponseGate = 0;
        state._serverStoppingRegistration = default;
        state._connectionClosedRegistration = default;
        state._moduleDrainingRegistration = default;
        state._invocationCancellation = supportsCooperativeCancellation
            ? new CancellationTokenSource()
            : null;
        state._deferredAdmissionCancellation = null;
        if (moduleDrainingToken.CanBeCanceled)
        {
            state._moduleDrainingRegistration = moduleDrainingToken.UnsafeRegister(
                static callbackState =>
                    ((ServerCallCancellationState)callbackState!).InvokeCancellation(
                        ServerCallCancellationReason.ModuleDraining),
                state);
        }
        // Register server shutdown before connection closure so forced server shutdown has a
        // deterministic reason when both tokens have already been canceled.
        if (serverStoppingToken.CanBeCanceled)
        {
            state._serverStoppingRegistration = serverStoppingToken.UnsafeRegister(
                static callbackState =>
                    ((ServerCallCancellationState)callbackState!).InvokeCancellation(
                        ServerCallCancellationReason.ServerStopping),
                state);
        }
        if (connectionClosedToken.CanBeCanceled)
        {
            state._connectionClosedRegistration = connectionClosedToken.UnsafeRegister(
                static callbackState =>
                    ((ServerCallCancellationState)callbackState!).InvokeCancellation(
                        ServerCallCancellationReason.ConnectionClosed),
                state);
        }

        return state;
    }

    internal void AttachAdmissionProgramUse(AdmissionProgram admissionProgram)
    {
        ArgumentNullException.ThrowIfNull(admissionProgram);
        if (Interlocked.CompareExchange(ref _admissionProgramUse, admissionProgram, null) is not null)
            throw new InvalidOperationException("An admission program use is already attached to this call.");
    }

    internal int EarlyInputStreamCount => Volatile.Read(ref _earlyInputStreamCount);

    internal void SetEarlyInputStreamCount(int streamCount)
        => Volatile.Write(ref _earlyInputStreamCount, streamCount);

    internal void TrackGeneratedInput(ServerGeneratedInputOwner input)
    {
        if (EarlyInputStreamCount == 0)
            return;
        input.Next = _generatedInputs;
        _generatedInputs = input;
    }

    internal ServerGeneratedInputOwner? TakeGeneratedInputs() => Interlocked.Exchange(ref _generatedInputs, null);

    // Transfer only after EnsureTrackedCallState succeeds and before the single response
    // continuation is started. No extra lock or reference survives the pooled owner's lease.
    internal void AttachDeferredMetrics(ref SharpLinkTelemetry.CallScope telemetry)
    {
        if (!telemetry.IsEnabled)
            return;
        System.Diagnostics.Debug.Assert(!_deferredMetrics.IsEnabled);
        _deferredMetrics = telemetry;
        telemetry = default;
    }

    internal void CompleteDeferredMetrics(Exception? exception = null)
    {
        if (_deferredMetrics.IsEnabled)
            SharpLinkServer.CompleteDeferredServerMetrics(ref _deferredMetrics, exception);
    }

    internal void AttachAdmissionLease(AdmissionLease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);
        AttachAdmissionPermit(lease);
    }

    private void AttachAdmissionPermit(object permit)
    {
        if (Interlocked.CompareExchange(ref _admissionPermit, permit, null) is not null)
            throw new InvalidOperationException("An admission lease is already attached to this call.");
    }

    // The producer holds a generation use until the count and its owner agree.
    // It drops that use before publication, so response cleanup does not wait
    // for the producer's separate result-source acknowledgement.
    internal void BindLogicalAdmission(AdmissionStateKernel kernel)
    {
        AttachAdmissionPermit(kernel);
        kernel.OnLeaseCreated();
    }

    // Only valid while holding a generation use. It already prevents a pool
    // return, but Dispose can still win before we choose the permit owner.
    internal bool CanBindPinnedAdmission => !Volatile.Read(ref _disposeRequested);

    internal void BindConcurrencyAdmission(ResizableConcurrencyState concurrency)
    {
        AttachAdmissionPermit(concurrency);
        concurrency.OwnerKernel.OnLeaseCreated();
    }

    internal void ReleaseBoundLogicalAdmission()
    {
        var permit = Volatile.Read(ref _admissionPermit);
        if (permit is AdmissionStateKernel kernel &&
            ReferenceEquals(Interlocked.CompareExchange(ref _admissionPermit, null, kernel), kernel))
        {
            kernel.OnLeaseDisposed();
        }
        else if (permit is ResizableConcurrencyState concurrency &&
            ReferenceEquals(Interlocked.CompareExchange(ref _admissionPermit, null, concurrency), concurrency))
        {
            try { concurrency.ReleaseReservedPermit(); }
            finally { concurrency.OwnerKernel.OnLeaseDisposed(); }
        }
    }

    private void ReleaseAdmissionPermit()
    {
        var permit = Interlocked.Exchange(ref _admissionPermit, null);
        if (permit is AdmissionLease lease)
        {
            lease.Dispose();
        }
        else if (permit is ResizableConcurrencyState concurrency)
        {
            try { concurrency.ReleaseReservedPermit(); }
            finally { concurrency.OwnerKernel.OnLeaseDisposed(); }
        }
        else
        {
            ((AdmissionStateKernel?)permit)?.OnLeaseDisposed();
        }
    }

    // Dispatch transfers its one original execution lease. The call owner
    // outlives application exception mapping, scope cleanup, and callbacks.
    internal void AttachExecutionLease(SharpLinkDynamicModuleLease lease)
    {
        lock (_lifetimeGate)
        {
            if (!_disposeRequested && !_executionLease.IsAcquired && lease.IsAcquired)
            {
                _executionLease = lease;
                return;
            }
        }

        lease.Dispose();
        throw new InvalidOperationException("A dynamic execution lease needs one live call owner.");
    }

    internal void AttachPayloadOwner(
        SharpLinkBufferWriterPool pool,
        IRpcByteBufferWriter owner)
    {
        ArgumentNullException.ThrowIfNull(pool);
        ArgumentNullException.ThrowIfNull(owner);
        if (Interlocked.CompareExchange(ref _payloadOwner, owner, null) is not null)
            throw new InvalidOperationException("A retained payload owner is already attached to this call.");
        _payloadPool = pool;
    }

    internal void AttachDecodedBytesPermit(ServerDecodedBytesPermit decodedBytesPermit)
    {
        ArgumentNullException.ThrowIfNull(decodedBytesPermit);
        if (Volatile.Read(ref _payloadOwner) is null)
            throw new InvalidOperationException("Decoded-byte ownership cannot outlive a call without its physical decoded payload owner.");
        if (Interlocked.CompareExchange(ref _decodedBytesOwner, decodedBytesPermit, null) is not null)
            throw new InvalidOperationException("Decoded-byte ownership is already attached to this call.");
    }

    internal void AttachDecodedBytes(ServerResourceGovernor governor, long decodedBytes)
    {
        ArgumentNullException.ThrowIfNull(governor);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(decodedBytes);
        if (Volatile.Read(ref _payloadOwner) is null)
            throw new InvalidOperationException("Decoded-byte ownership cannot outlive a call without its physical decoded payload owner.");
        if (Interlocked.CompareExchange(ref _decodedBytesOwner, DecodedBytesClaimingSentinel, null) is not null)
            throw new InvalidOperationException("Decoded-byte ownership is already attached to this call.");
        _decodedBytes = decodedBytes;
        Volatile.Write(ref _decodedBytesOwner, governor);
    }

    internal ServerCallCancellationLease CaptureLease(long requestId)
        => new(this, requestId, Volatile.Read(ref _leaseGeneration));

    internal bool TryAcquire(long expectedRequestId, long expectedGeneration)
    {
        lock (_lifetimeGate)
        {
            if (_disposeRequested || RequestId != expectedRequestId ||
                _leaseGeneration != expectedGeneration)
                return false;
            _externalUsers++;
            return true;
        }
    }

    internal bool TryActivateRequest(ServerDispatchPermit requestPermit)
    {
        Volatile.Read(ref s_beforeRequestActivationForTests)?.Invoke(this);
        lock (_terminalGate)
        {
            if (Reason != ServerCallCancellationReason.None)
                return false;
            requestPermit.Activate();
            return true;
        }
    }

    public void ReleaseUse()
    {
        var shouldDispose = false;
        lock (_lifetimeGate)
        {
            if (--_externalUsers < 0)
                throw new InvalidOperationException("Server call cancellation state use count underflowed.");
            shouldDispose = _disposeRequested && _externalUsers == 0;
        }
        if (shouldDispose)
            ReturnCore();
    }

    public bool TryCancel(ServerCallCancellationReason reason)
    {
        if (reason is ServerCallCancellationReason.None or ServerCallCancellationReason.Completed)
            throw new ArgumentOutOfRangeException(nameof(reason));

        return TryClaimTerminal(reason, signalCancellation: true, out _, out _);
    }

    public bool TryAcceptStreamData()
        => TryClaimStreamProgress(signalCancellation: true, out _);

    /// <summary>
    /// Claims the same stream-progress terminal boundary without invoking application cancellation
    /// callbacks on the caller thread. The caller must arrange <see cref="NotifyInvocationCancellation"/>
    /// when <paramref name="cancellationNotificationRequired"/> is true while retaining a lease.
    /// </summary>
    internal bool TryAcceptStreamDataDeferredCancellation(out bool cancellationNotificationRequired)
        => TryClaimStreamProgress(signalCancellation: false, out cancellationNotificationRequired);

    public bool TryClaimResponse()
        => TryClaimTerminal(
               ServerCallCancellationReason.Completed,
               signalCancellation: true,
               out var claimedReason,
               out _) &&
           claimedReason == ServerCallCancellationReason.Completed;

    internal void NotifyInvocationCancellation()
    {
        try
        {
            _invocationCancellation?.Cancel();
        }
        catch
        {
            // User cancellation callbacks are best-effort notification after terminal ownership
            // has already been decided. They cannot replace the selected RPC result.
        }
    }

    private bool TryClaimStreamProgress(
        bool signalCancellation,
        out bool cancellationNotificationRequired)
    {
        cancellationNotificationRequired = false;
        if (Reason != ServerCallCancellationReason.None)
            return false;

        var timeProvider = _timeProvider ?? throw new InvalidOperationException(
            "Server call state has no time provider.");
        if (Deadline.IsExpired(timeProvider))
        {
            _ = TryClaimTerminal(
                ServerCallCancellationReason.DeadlineExceeded,
                signalCancellation,
                out _,
                out cancellationNotificationRequired);
            return false;
        }

        return Reason == ServerCallCancellationReason.None;
    }

    private bool TryClaimTerminal(
        ServerCallCancellationReason proposedReason,
        bool signalCancellation,
        out ServerCallCancellationReason claimedReason,
        out bool cancellationNotificationRequired,
        bool checkDeadline = true)
    {
        if (proposedReason == ServerCallCancellationReason.None)
            throw new ArgumentOutOfRangeException(nameof(proposedReason));

        var claimed = false;
        cancellationNotificationRequired = false;
        IDeferredAdmissionCancellation? deferredAdmissionCancellation = null;
        lock (_terminalGate)
        {
            var reason = proposedReason;
            var timeProvider = _timeProvider ?? throw new InvalidOperationException(
                "Server call state has no time provider.");
            if (checkDeadline && reason != ServerCallCancellationReason.DeadlineExceeded &&
                Deadline.IsExpired(timeProvider))
                reason = ServerCallCancellationReason.DeadlineExceeded;

            if (Interlocked.CompareExchange(ref _reason, (int)reason, (int)ServerCallCancellationReason.None) !=
                (int)ServerCallCancellationReason.None)
            {
                claimedReason = Reason;
                return false;
            }

            claimed = true;
            claimedReason = reason;
            if (reason != ServerCallCancellationReason.Completed)
            {
                cancellationNotificationRequired = _invocationCancellation is not null;
                deferredAdmissionCancellation = _deferredAdmissionCancellation;
                _deferredAdmissionCancellation = null;
            }
        }

        if (claimedReason == ServerCallCancellationReason.Completed)
            return true;

        deferredAdmissionCancellation?.CancelFromDeferredCaller();

        if (signalCancellation && cancellationNotificationRequired)
        {
            NotifyInvocationCancellation();
            cancellationNotificationRequired = false;
        }
        return claimed;
    }

    public bool TryRecordAbandoned()
        => IsAbandoned && Interlocked.Exchange(ref _abandonedRecorded, 1) == 0;

    public bool TryClaimModuleDrainResponse()
        => Reason == ServerCallCancellationReason.ModuleDraining &&
           Interlocked.Exchange(ref _moduleDrainResponseClaimed, 1) == 0;

    public void Dispose()
    {
        var shouldDispose = false;
        lock (_lifetimeGate)
        {
            if (_disposeRequested)
                return;
            Volatile.Write(ref _disposeRequested, true);
            shouldDispose = _externalUsers == 0;
        }
        if (shouldDispose)
            ReturnCore();
    }

    private void InvokeCancellation(ServerCallCancellationReason reason)
    {
        lock (_lifetimeGate)
        {
            if (_disposeRequested)
                return;
            _externalUsers++;
        }

        try
        {
            TryCancel(reason);
        }
        finally
        {
            ReleaseUse();
        }
    }

    private void ReturnCore()
    {
        var executionLease = _executionLease;
        _executionLease = default;
        try
        {
            ClearOwnedResources();
        }
        finally
        {
            executionLease.Dispose();
        }

        // The detached response consumes the inner source and releases the binding/scope
        // after physical cleanup. Do not publish the state to the pool until both exit.
        // Normal calls still return directly after the original cleanup boundary.
        RetainAfterPhysicalCleanup();
    }

    private static ServerCallCancellationState? TakeRetained()
        => TakeRetained(PoolShards, Environment.CurrentManagedThreadId & ShardMask);

    // The explicit shard set lets race tests exercise this same lookup against an
    // isolated pool. The optional test seam is reached only outside shard gates.
    internal static ServerCallCancellationState? TakeRetained(
        RetainedShard[] shards, int home, Action? beforeContendedRetry = null)
    {
        var local = shards[home];
        lock (local.Gate)
        {
            if (local.Count != 0)
                return local.PopUnderGate();
        }

        // Preserve the nonblocking donor fast path. Distinguish a nonempty
        // observation whose lock was busy from a donor observed empty.
        var contended = 0;
        for (var offset = 1; offset < ShardCount; offset++)
        {
            var index = (home + offset) & ShardMask;
            var donor = shards[index];
            if (Volatile.Read(ref donor.Count) == 0)
                continue;
            if (!donor.Gate.TryEnter())
            {
                contended |= 1 << index;
                continue;
            }

            try
            {
                if (donor.Count != 0)
                    return donor.PopUnderGate();
            }
            finally
            {
                donor.Gate.Exit();
            }
        }

        if (contended == 0)
            return null;

        // Only a failed complete scan with observed contention pays this cost.
        // Recheck each previously busy donor at most once under its gate.
        // Never nest gates, retry indefinitely, or wait on an empty observation.
        beforeContendedRetry?.Invoke();
        for (var offset = 1; offset < ShardCount; offset++)
        {
            var index = (home + offset) & ShardMask;
            if ((contended & (1 << index)) == 0)
                continue;
            var donor = shards[index];
            lock (donor.Gate)
            {
                if (donor.Count != 0)
                    return donor.PopUnderGate();
            }
        }

        // The pool may really have become empty while the donor scan raced.
        return null;
    }

    private static void Retain(ServerCallCancellationState state)
    {
        var home = Environment.CurrentManagedThreadId & ShardMask;
        var local = PoolShards[home];
        lock (local.Gate)
        {
            if (local.Count < ShardCapacity)
            {
                local.PushUnderGate(state);
                return;
            }
        }

        // Each stripe caps independently: at most ShardCount*ShardCapacity states
        // are retained even when different threads return concurrently.
        for (var offset = 1; offset < ShardCount; offset++)
        {
            var spare = PoolShards[(home + offset) & ShardMask];
            if (Volatile.Read(ref spare.Count) >= ShardCapacity || !spare.Gate.TryEnter())
                continue;

            try
            {
                if (spare.Count < ShardCapacity)
                {
                    spare.PushUnderGate(state);
                    return;
                }
            }
            finally
            {
                spare.Gate.Exit();
            }
        }
    }

    internal sealed class RetainedShard
    {
        internal readonly Lock Gate = new();
        internal int Count;
        private ServerCallCancellationState?[]? _items;

        internal ServerCallCancellationState PopUnderGate()
        {
            var items = _items!;
            var index = --Count;
            var item = items[index]!;
            items[index] = null;
            return item;
        }

        internal void PushUnderGate(ServerCallCancellationState state)
        {
            var items = _items ??= new ServerCallCancellationState?[ShardCapacity];
            items[Count++] = state;
        }
    }

    private void ClearOwnedResources()
    {
        // Dispatch completes transferred metrics before releasing its physical owner.
        // Never invoke Meter callbacks from pool return or a cancellation callback.
        System.Diagnostics.Debug.Assert(!_deferredMetrics.IsEnabled);
        _deferredMetrics = default;
        _moduleDrainingRegistration.Dispose();
        _connectionClosedRegistration.Dispose();
        _serverStoppingRegistration.Dispose();
        _invocationCancellation?.Dispose();
        // A partition may sample a user clock as its last permit is returned.
        // Finish the remaining ownership chain even when that sample fails.
        Exception? failure = null;
        try { ReleaseAdmissionPermit(); }
        catch (Exception exception) { failure = exception; }
        try { Interlocked.Exchange(ref _admissionProgramUse, null)?.ReleaseUse(); }
        catch (Exception exception) { failure ??= exception; }
        var payloadOwner = Interlocked.Exchange(ref _payloadOwner, null);
        var payloadPool = Interlocked.Exchange(ref _payloadPool, null);
        var decodedBytesOwner = Interlocked.Exchange(ref _decodedBytesOwner, null);
        var decodedBytes = _decodedBytes;
        _decodedBytes = 0;
        if (payloadOwner is not null)
        {
            try
            {
                (payloadPool ?? throw new InvalidOperationException("A retained payload has no owning pool."))
                    .Return(payloadOwner);
            }
            catch (Exception exception) { failure ??= exception; }
        }
        if (decodedBytesOwner is not null)
        {
            try { ReleaseDecodedBytesOwner(decodedBytesOwner, decodedBytes); }
            catch (Exception exception) { failure ??= exception; }
        }
        if (failure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
        System.Diagnostics.Debug.Assert(_deferredAdmissionCancellation is null);
        _deferredAdmissionCancellation = null;
        _invocationCancellation = null;
        _connectionClosedRegistration = default;
        _serverStoppingRegistration = default;
        _moduleDrainingRegistration = default;
        RequestId = 0;
        Deadline = default;
        _timeProvider = null;
        _reason = (int)ServerCallCancellationReason.None;
        _abandonedRecorded = 0;
        _moduleDrainResponseClaimed = 0;
        _earlyInputStreamCount = 0;
    }

    private static void ReleaseDecodedBytesOwner(object? owner, long decodedBytes)
    {
        if (owner is ServerDecodedBytesPermit permit)
            permit.Dispose();
        else if (owner is ServerResourceGovernor governor)
            governor.ReleaseDecodedBytes(decodedBytes);
    }
}
