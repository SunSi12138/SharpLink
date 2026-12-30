namespace SharpLink.Server;

internal enum ServerCallAdmissionResult : byte
{
    Acquired,
    Unavailable,
    PerConnectionCapacityExhausted,
    ServerCapacityExhausted,
    PeerConcurrencyExhausted,
    PeerPartitionCapacityExhausted
}

/// <summary>
/// Owns server-wide call-admission accounting and the local-to-global capacity transfer.
/// Server lifecycle and drain publication remain owned by <see cref="SharpLinkServer"/> and are
/// observed through direct calls on that sealed owner so extraction adds no delegate dispatch to
/// the request hot path.
/// </summary>
internal sealed class ServerCallAdmission
{
    private const int DecodeRequestPermitPoolSize = 16;
    private readonly SharpLinkServer _server;
    private ServerCallCapacityLimits _limits;
    private ServerRequestPermit?[]? _decodeRequestPermits;
    internal readonly CacheLinePad _padGlobalBefore = default;
    private int _globalActiveCalls;
    internal readonly CacheLinePad _padPendingBefore = default;
    private int _pendingCallAdmissions;
    internal readonly CacheLinePad _padPendingAfter = default;

    internal ServerCallAdmission(
        SharpLinkServer server,
        int maxConcurrentCallsPerConnection,
        int maxConcurrentCallsPerServer)
    {
        ArgumentNullException.ThrowIfNull(server);
        _server = server;
        _limits = ServerCallCapacityLimits.CreateValidated(
            maxConcurrentCallsPerConnection,
            maxConcurrentCallsPerServer);
    }

    internal int ActiveCallCount => Volatile.Read(ref _globalActiveCalls);

    internal int PendingCallAdmissions => Volatile.Read(ref _pendingCallAdmissions);

    internal int MaxConcurrentCallsPerConnection
        => Volatile.Read(ref _limits).MaxConcurrentCallsPerConnection;

    internal int MaxConcurrentCallsPerServer
        => Volatile.Read(ref _limits).MaxConcurrentCallsPerServer;

    internal ServerResourceGovernor ResourceGovernor => _server.ResourceGovernorForCallAdmission;

    internal void UpdateLimits(ServerCallCapacityLimits limits)
    {
        ArgumentNullException.ThrowIfNull(limits);
        Volatile.Write(ref _limits, limits);
    }

    internal ServerCallAdmissionResult TryAcquireCall(ServerConnectionState connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (!_server.IsRunningForCallAdmission)
            return ServerCallAdmissionResult.Unavailable;

        Interlocked.Increment(ref _pendingCallAdmissions);
        try
        {
            // Stop can begin between the first Running check and the pending increment. Once this
            // check succeeds, the pending count covers every local -> global transfer and rollback.
            if (!_server.IsRunningForCallAdmission)
                return ServerCallAdmissionResult.Unavailable;

            // One immutable snapshot is the acquisition linearization point relative to capacity
            // updates. Both independent limits are therefore evaluated from the same generation.
            var limits = Volatile.Read(ref _limits);
            connection.DeadlineScheduler.EnsureMaxCalls(limits.MaxConcurrentCallsPerConnection);
            if (!connection.TryAcquireCall(limits.MaxConcurrentCallsPerConnection))
            {
                return connection.LifecycleState == ServerConnectionLifecycleState.Ready
                    ? ServerCallAdmissionResult.PerConnectionCapacityExhausted
                    : ServerCallAdmissionResult.Unavailable;
            }

#if DEBUG
            connection.NotifyAfterLocalCallAdmissionForTesting();
#endif

            if (!TryAcquireGlobalCall(limits.MaxConcurrentCallsPerServer))
            {
                // The provisional global increment remains owned until the paired local slot is
                // released so drain cannot observe zero global calls while local ownership remains.
                ReleasePhysicalCall(connection);
                return ServerCallAdmissionResult.ServerCapacityExhausted;
            }

            if (connection.PeerPartition is { } peer)
            {
                var result = TryAcquirePeer(connection, peer);
                if (result != ServerCallAdmissionResult.Acquired)
                    return result;
            }

            if (_server.IsRunningForCallAdmission)
                return ServerCallAdmissionResult.Acquired;

            ReleaseCall(connection);
            return ServerCallAdmissionResult.Unavailable;
        }
        finally
        {
            EndPendingCallAdmission(connection);
        }
    }

    internal ServerCallAdmissionResult TryReserveCall(
        ServerConnectionState connection,
        out ServerRequestPermit? permit)
        => TryReserveCall(connection, testHooks: null, out permit);

    internal ServerCallAdmissionResult TryReserveCall(
        ServerConnectionState connection,
        ServerRequestPermitTestHooks? testHooks,
        out ServerRequestPermit? permit)
        => TryReserveCall(connection, testHooks, mayDecode: true, out permit);

    internal ServerCallAdmissionResult TryReserveCall(
        ServerConnectionState connection,
        ServerRequestPermitTestHooks? testHooks,
        bool mayDecode,
        out ServerRequestPermit? permit)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var admission = TryAcquireCall(connection);
        if (admission != ServerCallAdmissionResult.Acquired)
        {
            permit = null;
            return admission;
        }

        try
        {
            permit = new ServerRequestPermit(this, connection, testHooks, mayDecode);
            return ServerCallAdmissionResult.Acquired;
        }
        catch
        {
            // Capacity is already owned when permit materialization begins. Roll both scopes back
            // synchronously if construction fails so no admitted slot can become orphaned.
            ReleaseCall(connection);
            throw;
        }
    }

    internal ServerCallAdmissionResult TryReserveDispatchCall(
        ServerConnectionState connection,
        bool mayDecode,
        bool reusePlainPermit,
        out ServerDispatchPermit permit)
    {
        var result = TryAcquireCall(connection);
        if (result != ServerCallAdmissionResult.Acquired)
        {
            permit = default;
            return result;
        }

        try
        {
            // The admission is already granted. A busy slot (or a retired one) cannot
            // change capacity or rejection behavior; just use the original permit.
            if (!mayDecode && reusePlainPermit && connection.TryRentPlainRequestPermit(this, out permit))
                return ServerCallAdmissionResult.Acquired;

            if (mayDecode && TryRentDecodeRequestPermit(connection, out permit))
                return ServerCallAdmissionResult.Acquired;

            permit = new ServerDispatchPermit(new ServerRequestPermit(this, connection, testHooks: null, mayDecode));
            return ServerCallAdmissionResult.Acquired;
        }
        catch
        {
            ReleaseCall(connection);
            throw;
        }
    }

    private bool TryRentDecodeRequestPermit(ServerConnectionState connection, out ServerDispatchPermit permit)
    {
        var pool = Volatile.Read(ref _decodeRequestPermits);
        if (pool is null)
        {
            var created = new ServerRequestPermit?[DecodeRequestPermitPoolSize];
            pool = Interlocked.CompareExchange(ref _decodeRequestPermits, created, null) ?? created;
        }

        var first = Environment.CurrentManagedThreadId;
        for (var i = 0; i < pool.Length; i++)
        {
            ref var slot = ref pool[(first + i) & (DecodeRequestPermitPoolSize - 1)];
            if (Volatile.Read(ref slot) is not null &&
                Interlocked.Exchange(ref slot, null) is { } cached)
            {
                permit = cached.RentPooledDecode(connection);
                return true;
            }
        }

        var fresh = new ServerRequestPermit(this, connection, pooledDecode: true);
        permit = fresh.RentPooledDecode(connection);
        return true;
    }

    internal void TryReturnDecodeRequestPermit(ServerRequestPermit permit)
    {
        var pool = Volatile.Read(ref _decodeRequestPermits);
        if (pool is null)
            return;

        var first = Environment.CurrentManagedThreadId;
        for (var i = 0; i < pool.Length; i++)
        {
            ref var slot = ref pool[(first + i) & (DecodeRequestPermitPoolSize - 1)];
            if (Volatile.Read(ref slot) is null &&
                Interlocked.CompareExchange(ref slot, permit, null) is null)
            {
                return;
            }
        }
    }

    private ServerCallAdmissionResult TryAcquirePeer(
        ServerConnectionState connection, PeerInboundConcurrency.Partition peer)
    {
        var result = ServerCallAdmissionResult.Unavailable;
        try { return result = peer.TryAcquire(); }
        finally
        {
            if (result != ServerCallAdmissionResult.Acquired)
                ReleasePhysicalCall(connection);
        }
    }

    internal void ReleaseCall(ServerConnectionState connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        connection.PeerPartition?.Release();
        ReleasePhysicalCall(connection);
    }

    private void ReleasePhysicalCall(ServerConnectionState connection)
    {
        connection.ReleaseCall();
        ReleaseGlobalCall();
        if (!_server.IsRunningForCallAdmission)
            _server.TrySignalCallsDrainedForCallAdmission(connection);
    }

    private bool TryAcquireGlobalCall(int maxConcurrentCallsPerServer)
    {
        if (Interlocked.Increment(ref _globalActiveCalls) <= maxConcurrentCallsPerServer)
            return true;

        // The caller owns both provisional slots at this point. It must release the connection slot
        // before decrementing this global slot so server drain cannot become visible between them.
        return false;
    }

    private void ReleaseGlobalCall()
    {
        var active = Interlocked.Decrement(ref _globalActiveCalls);
        if (active < 0)
            throw new InvalidOperationException("Server global active call count underflowed.");
    }

    private void EndPendingCallAdmission(ServerConnectionState connection)
    {
        var remaining = Interlocked.Decrement(ref _pendingCallAdmissions);
        if (remaining < 0)
            throw new InvalidOperationException("Server pending call admission count underflowed.");
        if (remaining == 0 && !_server.IsRunningForCallAdmission)
            _server.TrySignalCallsDrainedForCallAdmission(connection);
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Explicit, Size = 64)]
    internal struct CacheLinePad;
}

/// <summary>
/// Unique owner for one accepted request's call capacity and optional decode resources.
/// A Reserved permit already owns local/global call capacity; activation is only a lifecycle phase
/// transition, preserving the existing drain-safe accounting until the two-phase lifecycle changes.
/// </summary>
internal sealed class ServerRequestPermit : IDisposable, IDispatchPermitCarrier
{
    private const int Reserved = 0;
    private const int Activating = 1;
    private const int Active = 2;
    private const int Releasing = 3;
    private const int Disposed = 4;

    private readonly ServerCallAdmission _admission;
    private ServerConnectionState? _connection;
    private readonly ServerRequestPermitTestHooks? _testHooks;
    private readonly Lock? _resourceGate;
    private readonly ServerDecodePermit? _reusableDecodePermit;
    private readonly bool _pooledDecode;
    private ServerDecodePermit? _decodePermit;
    private long _generation;
    private int _state = Reserved;

    internal ServerRequestPermit(
        ServerCallAdmission admission,
        ServerConnectionState connection,
        ServerRequestPermitTestHooks? testHooks,
        bool mayDecode = true)
    {
        // The wire compression flag fixes resource capability before publication. A
        // plain request cannot later attach decode resources or upgrade this mode.
        _resourceGate = mayDecode ? new Lock() : null;
        _admission = admission ?? throw new ArgumentNullException(nameof(admission));
        _connection = connection ?? throw new ArgumentNullException(nameof(connection));
        _testHooks = testHooks;
    }

    internal ServerRequestPermit(
        ServerCallAdmission admission,
        ServerConnectionState connection,
        bool pooledDecode)
    {
        _resourceGate = new Lock();
        _admission = admission ?? throw new ArgumentNullException(nameof(admission));
        _connection = connection ?? throw new ArgumentNullException(nameof(connection));
        _reusableDecodePermit = new ServerDecodePermit(admission.ResourceGovernor, 0);
        _pooledDecode = pooledDecode;
        _state = Disposed;
    }

    internal ServerDispatchPermit RentPooledDecode(ServerConnectionState connection)
    {
        lock (_resourceGate!)
        {
            _connection = connection;
            _decodePermit = null;
            _generation++;
            Volatile.Write(ref _state, Reserved);
            return new ServerDispatchPermit(this, _generation);
        }
    }

    ServerDispatchPermit IDispatchPermitCarrier.AsDispatchPermit() => new(this);

    internal bool IsReserved => Volatile.Read(ref _state) == Reserved;

    internal bool IsActive => Volatile.Read(ref _state) == Active;

    internal bool IsActiveFor(ServerConnectionState connection, long generation)
    {
        if (!_pooledDecode)
            return generation == 0 && IsActive && ReferenceEquals(_connection, connection);
        lock (_resourceGate!)
            return generation == _generation && IsActive && ReferenceEquals(_connection, connection);
    }

    internal bool IsReservedForGeneration(long expectedGeneration)
    {
        lock (_resourceGate!)
            return _generation == expectedGeneration && Volatile.Read(ref _state) == Reserved;
    }

    internal bool IsActiveForGeneration(long expectedGeneration)
    {
        lock (_resourceGate!)
            return _generation == expectedGeneration && Volatile.Read(ref _state) == Active;
    }

    internal bool TryAcquireDecodePermit(
        long retainedCompressedBytes,
        out ServerDecodePermit? decodePermit)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(retainedCompressedBytes);
        if (_resourceGate is null)
        {
            decodePermit = null;
            return false;
        }

        lock (_resourceGate)
        {
            if (Volatile.Read(ref _state) != Reserved || _decodePermit is not null)
            {
                decodePermit = null;
                return false;
            }

            if (!_admission.ResourceGovernor.TryAcquireDecode(retainedCompressedBytes, _reusableDecodePermit, out decodePermit))
                return false;

            _decodePermit = decodePermit;
            return true;
        }
    }

    internal bool TryAcquireDecodePermit(
        long expectedGeneration,
        long retainedCompressedBytes,
        out ServerDecodePermit? decodePermit)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(retainedCompressedBytes);
        lock (_resourceGate!)
        {
            if (_generation != expectedGeneration || Volatile.Read(ref _state) != Reserved || _decodePermit is not null)
            {
                decodePermit = null;
                return false;
            }

            if (!_admission.ResourceGovernor.TryAcquireDecode(retainedCompressedBytes, _reusableDecodePermit, out decodePermit))
                return false;

            _decodePermit = decodePermit;
            return true;
        }
    }

    internal bool TryAcquireDecodePermit(
        ServerRetainedCompressedPermit retainedPermit,
        out ServerDecodePermit? decodePermit)
    {
        ArgumentNullException.ThrowIfNull(retainedPermit);
        if (_resourceGate is null)
        {
            decodePermit = null;
            return false;
        }

        lock (_resourceGate)
        {
            if (Volatile.Read(ref _state) != Reserved || _decodePermit is not null)
            {
                decodePermit = null;
                return false;
            }

            if (!_admission.ResourceGovernor.TryAcquireDecode(retainedPermit, _reusableDecodePermit, out decodePermit))
                return false;

            _decodePermit = decodePermit;
            return true;
        }
    }

    internal bool TryAcquireDecodePermit(
        long expectedGeneration,
        ServerRetainedCompressedPermit retainedPermit,
        out ServerDecodePermit? decodePermit)
    {
        ArgumentNullException.ThrowIfNull(retainedPermit);
        lock (_resourceGate!)
        {
            if (_generation != expectedGeneration || Volatile.Read(ref _state) != Reserved || _decodePermit is not null)
            {
                decodePermit = null;
                return false;
            }

            if (!_admission.ResourceGovernor.TryAcquireDecode(retainedPermit, _reusableDecodePermit, out decodePermit))
                return false;

            _decodePermit = decodePermit;
            return true;
        }
    }

    internal Action? BeforeDisposeDetachedDecodePermitForTests { get; set; }

    internal void ReleaseDecodeResources()
    {
        if (_resourceGate is null)
        {
            if (Volatile.Read(ref _state) is Activating or Active)
                throw new InvalidOperationException("Decode resources cannot be detached after call activation.");
            return;
        }
        lock (_resourceGate)
        {
            var current = Volatile.Read(ref _state);
            if (current is Activating or Active)
            {
                throw new InvalidOperationException(
                    "Decode resources cannot be detached after call activation.");
            }
            if (current is Releasing or Disposed)
                return;

            var decodePermit = _decodePermit;
            _decodePermit = null;
            decodePermit?.Dispose();
        }
    }

    internal void ReleaseDecodeResources(long expectedGeneration)
    {
        lock (_resourceGate!)
        {
            if (_generation != expectedGeneration)
                return;
            var current = Volatile.Read(ref _state);
            if (current is Activating or Active)
            {
                throw new InvalidOperationException(
                    "Decode resources cannot be detached after call activation.");
            }
            if (current is Releasing or Disposed)
                return;

            var decodePermit = _decodePermit;
            _decodePermit = null;
            BeforeDisposeDetachedDecodePermitForTests?.Invoke();
            decodePermit?.Dispose();
        }
    }

    internal void TransferDecodedBytesTo(ServerCallCancellationState callState)
        => TransferDecodedBytesToCore(expectedGeneration: 0, callState);

    internal void TransferDecodedBytesTo(long expectedGeneration, ServerCallCancellationState callState)
        => TransferDecodedBytesToCore(expectedGeneration, callState);

    private void TransferDecodedBytesToCore(long expectedGeneration, ServerCallCancellationState callState)
    {
        ArgumentNullException.ThrowIfNull(callState);
        if (_resourceGate is null)
            return;

        ServerResourceGovernor? governor = null;
        long decodedBytes = 0;
        var hasDecodedBytes = false;
        lock (_resourceGate)
        {
            if (expectedGeneration != 0 && _generation != expectedGeneration)
                return;
            var decodePermit = _decodePermit;
            if (decodePermit is null)
                return;
            hasDecodedBytes = decodePermit.TryDetachDecodedBytes(out governor, out decodedBytes);
        }

        if (!hasDecodedBytes)
            return;

        try
        {
            callState.AttachDecodedBytes(governor!, decodedBytes);
        }
        catch
        {
            governor!.ReleaseDecodedBytes(decodedBytes);
            throw;
        }
    }

    internal void Activate(long expectedGeneration)
    {
        lock (_resourceGate!)
        {
            if (_generation != expectedGeneration)
                throw new ObjectDisposedException(nameof(ServerRequestPermit));
            ActivateLocked();
        }
    }

    private void ActivateLocked()
    {
        var current = Volatile.Read(ref _state);
        if (current is Releasing or Disposed)
            throw new ObjectDisposedException(nameof(ServerRequestPermit));
        if (current != Reserved)
            throw new InvalidOperationException("Only a reserved call permit can be activated.");
        if (_decodePermit is not null && !_decodePermit.IsDecodeCompleted)
        {
            throw new InvalidOperationException(
                "A request with decode resources cannot be activated before decode completes.");
        }

        var observed = Interlocked.CompareExchange(ref _state, Activating, Reserved);
        if (observed != Reserved)
        {
            if (observed is Releasing or Disposed)
                throw new ObjectDisposedException(nameof(ServerRequestPermit));
            throw new InvalidOperationException("Only a reserved call permit can be activated.");
        }

        Volatile.Write(ref _state, Active);
    }

    internal void Activate()
    {
        if (_resourceGate is null)
        {
            var previous = Interlocked.CompareExchange(ref _state, Active, Reserved);
            if (previous is Releasing or Disposed)
                throw new ObjectDisposedException(nameof(ServerRequestPermit));
            if (previous != Reserved)
                throw new InvalidOperationException("Only a reserved call permit can be activated.");
            return;
        }
        lock (_resourceGate)
            ActivateLocked();
    }

    internal void Dispose(long expectedGeneration)
    {
        var spinner = new SpinWait();
        ServerConnectionState? connection;
        while (true)
        {
            lock (_resourceGate!)
            {
                if (_generation != expectedGeneration)
                    return;
                var observed = Volatile.Read(ref _state);
                if (observed == Disposed)
                    return;
                if (observed is not (Activating or Releasing))
                {
                    Volatile.Write(ref _state, Releasing);
                    var decodePermit = _decodePermit;
                    _decodePermit = null;
                    connection = _connection;
                    _connection = null;
                    try
                    {
                        decodePermit?.Dispose();
                    }
                    catch
                    {
                        Volatile.Write(ref _state, Disposed);
                        if (connection is not null)
                            _admission.ReleaseCall(connection);
                        throw;
                    }
                    break;
                }
            }

            spinner.SpinOnce();
        }

        var succeeded = false;
        try
        {
            if (connection is not null)
                _admission.ReleaseCall(connection);
            succeeded = true;
        }
        finally
        {
            Volatile.Write(ref _state, Disposed);
        }

        if (succeeded && _pooledDecode && Volatile.Read(ref _generation) < long.MaxValue)
            _admission.TryReturnDecodeRequestPermit(this);
    }

    public void Dispose()
    {
        var spinner = new SpinWait();
        while (true)
        {
            var observed = Volatile.Read(ref _state);
            switch (observed)
            {
                case Reserved:
                    if (!TryClaimRelease(Reserved))
                        continue;
                    ReleaseBackingCapacity();
                    return;
                case Activating:
                    spinner.SpinOnce();
                    continue;
                case Active:
                    if (!TryClaimRelease(Active))
                        continue;
                    ReleaseBackingCapacity();
                    return;
                case Releasing:
                    _testHooks?.DisposeObservedReleasing?.Invoke();
                    spinner.SpinOnce();
                    continue;
                case Disposed:
                    return;
                default:
                    throw new InvalidOperationException("Unknown server request permit state.");
            }
        }
    }

    private bool TryClaimRelease(int expectedState)
    {
        if (_resourceGate is null)
            return Interlocked.CompareExchange(ref _state, Releasing, expectedState) == expectedState;
        lock (_resourceGate)
        {
            if (Volatile.Read(ref _state) != expectedState)
                return false;
            return Interlocked.CompareExchange(ref _state, Releasing, expectedState) == expectedState;
        }
    }

    private void ReleaseBackingCapacity()
    {
        try
        {
            _testHooks?.ReleaseClaimed?.Invoke();
            ServerDecodePermit? decodePermit = null;
            if (_resourceGate is { } resourceGate)
            {
                lock (resourceGate)
                {
                    decodePermit = _decodePermit;
                    _decodePermit = null;
                }
            }

            try
            {
                decodePermit?.Dispose();
            }
            finally
            {
                _admission.ReleaseCall(_connection!);
            }
        }
        finally
        {
            Volatile.Write(ref _state, Disposed);
        }
    }
}

internal sealed class ServerRequestPermitTestHooks
{
    internal Action? ReleaseClaimed { get; init; }

    internal Action? DisposeObservedReleasing { get; init; }
}
