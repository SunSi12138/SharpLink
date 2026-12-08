namespace SharpLink.Server;

internal enum ServerConnectionLifecycleState : byte
{
    Handshaking,
    Ready,
    Draining,
    Closed
}

/// <summary>Owns all mutable server state associated with one physical RPC connection.</summary>
internal sealed partial class ServerConnectionState
{
    private readonly CancellationTokenSource _connectionCancellation;
    private readonly CancellationToken _connectionToken;
    private readonly TimeProvider _timeProvider;
    private readonly TaskCompletionSource _sessionCompleted =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _callsDrained =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _sessionLoopCompleted =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConcurrentDictionary<ServiceRegistration, ConnectionServiceEntry> _services = [];
    private SharpLinkAuthenticationContext? _authenticationContext;
    private SharpLinkCallContextSnapshot? _defaultCallContext;
    private SharedReadLoopMetadataCache? _sharedReadLoopMetadata;
    private long _lastAcceptedRequestId;
    private int _activeCalls;
    private int _lifecycleState = (int)ServerConnectionLifecycleState.Handshaking;
    private int _sessionLoopState;
    private int _closeStarted;
    private Task? _serviceCleanupTask;
#if DEBUG
    private readonly Action? _afterLocalCallAdmission;
#endif

    internal ServerConnectionState(
        RpcSession session,
        IRpcGeneratedServerBridge generatedBridge,
        StripedLongMap<ServerCallCancellationState> callCancellations,
        CancellationToken serverToken,
        TimeProvider timeProvider,
        int maxConcurrentCalls = 1024
#if DEBUG
        , Action? afterLocalCallAdmission = null
#endif
        , ServerCallAdmission? plainRequestPermitAdmission = null)
    {
        _plainRequestPermitAdmission = plainRequestPermitAdmission;
        Session = session ?? throw new ArgumentNullException(nameof(session));
        GeneratedBridge = generatedBridge ?? throw new ArgumentNullException(nameof(generatedBridge));
        CallCancellations = callCancellations ?? throw new ArgumentNullException(nameof(callCancellations));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        DeadlineScheduler = new ServerCallDeadlineScheduler(
            CallCancellations,
            maxConcurrentCalls,
            _timeProvider);
        _connectionCancellation = CancellationTokenSource.CreateLinkedTokenSource(serverToken);
        _connectionToken = _connectionCancellation.Token;
#if DEBUG
        _afterLocalCallAdmission = afterLocalCallAdmission;
#endif
    }

    internal RpcSession Session { get; }
    internal Guid NStudyPhysicalIdentity { get; } = Guid.NewGuid();
    internal NStudyServerBindings NStudyBindings { get; } = new();

    internal IRpcGeneratedServerBridge GeneratedBridge { get; }

    internal SharpLinkAuthenticationContext? AuthenticationContext
        => Volatile.Read(ref _authenticationContext);

    internal SharpLinkCallContextSnapshot? DefaultCallContext
        => Volatile.Read(ref _defaultCallContext);

    internal SharpLinkCallContextSnapshot GetCallContextSnapshot(
        RpcDeadline deadline,
        SharpLinkMetadata? metadata)
    {
        if (!deadline.HasValue && metadata is null &&
            Volatile.Read(ref _defaultCallContext) is { } defaultCallContext)
        {
            return defaultCallContext;
        }

        return new SharpLinkCallContextSnapshot(
            Session.Id,
            Volatile.Read(ref _authenticationContext),
            deadline,
            _timeProvider,
            metadata);
    }

    // Only the original shared-memory read loop calls this before dispatch can suspend.
    internal SharpLinkMetadata DecodeSharedReadLoopMetadata(ReadOnlySequence<byte> payload)
        => payload.Length <= SharedReadLoopMetadataCache.MaxWireBytes
            ? (_sharedReadLoopMetadata ??= new()).Decode(payload)
            : ProtocolV2PayloadCodec.ReadMetadata(payload);

    private sealed class SharedReadLoopMetadataCache
    {
        // The bound limits retained bytes, not the configured metadata allowance.
        internal const int MaxWireBytes = 128;
        private readonly byte[] _wire = new byte[2 * MaxWireBytes];
        private int _activeOffset;
        private int _activeLength;
        private SharpLinkMetadata? _metadata;

        internal SharpLinkMetadata Decode(ReadOnlySequence<byte> payload)
        {
            var nextOffset = MaxWireBytes - _activeOffset;
            var staged = _wire.AsMemory(nextOffset, (int)payload.Length);
            var retainStaged = false;
            try
            {
                // Shared input can change underneath a read lease. Both checks use
                // the same private bytes, including when the ring result is split.
                payload.CopyTo(staged.Span);
                var active = _wire.AsSpan(_activeOffset, _activeLength);
                if (_metadata is { } previous && staged.Span.SequenceEqual(active))
                    return previous;

                var decoded = ProtocolV2PayloadCodec.ReadMetadata(new ReadOnlySequence<byte>(staged));
                // Promote only validated private bytes; the older slot can now be
                // wiped instead of copying the staged bytes a second time.
                active.Clear();
                _activeOffset = nextOffset;
                _activeLength = staged.Length;
                _metadata = decoded;
                retainStaged = true;
                return decoded;
            }
            finally
            {
                if (!retainStaged)
                    staged.Span.Clear();
            }
        }

        internal void Clear()
        {
            _wire.AsSpan().Clear();
            _metadata = null;
        }
    }

    internal StripedLongMap<ServerCallCancellationState> CallCancellations { get; }

    internal ServerCallDeadlineScheduler DeadlineScheduler { get; }

    internal CancellationToken ConnectionToken => _connectionToken;

    internal Task SessionTask => _sessionCompleted.Task;

    internal Task ServiceCleanupTask => Volatile.Read(ref _serviceCleanupTask) ?? Task.CompletedTask;

    internal int ActiveCalls => Volatile.Read(ref _activeCalls);

    /// <summary>
    /// Validates a stable server-connection lifecycle snapshot at a transition or test boundary.
    /// This intentionally stays outside the request/frame hot path and takes no locks.
    /// </summary>
    internal void AssertStateInvariant()
    {
        if (ActiveCalls < 0)
            throw new InvalidOperationException("Server connection active call count became negative.");

        var state = LifecycleState;
        var sessionAcceptsCalls = Session.CanAcceptCalls;
        if (state == ServerConnectionLifecycleState.Ready &&
            (!sessionAcceptsCalls || Session.NegotiatedOptions is null || DefaultCallContext is null))
        {
            throw new InvalidOperationException(
                "A Ready server connection must have a negotiated, call-accepting Session and a published authentication/call-context snapshot at a stable lifecycle boundary.");
        }
        if (sessionAcceptsCalls && state is (
                ServerConnectionLifecycleState.Draining or
                ServerConnectionLifecycleState.Closed))
        {
            throw new InvalidOperationException(
                "A draining or closed server connection must not reference a Session that accepts new calls at a stable lifecycle boundary.");
        }
    }

    internal long LastAcceptedRequestId => Volatile.Read(ref _lastAcceptedRequestId);

    internal ServerConnectionLifecycleState LifecycleState
        => (ServerConnectionLifecycleState)Volatile.Read(ref _lifecycleState);

    internal void MarkSessionLoopStarted()
    {
        if (Interlocked.CompareExchange(ref _sessionLoopState, 1, 0) != 0)
            throw new InvalidOperationException("Server connection session loop was already started.");
    }

    internal void MarkSessionLoopCompleted()
    {
        if (Interlocked.Exchange(ref _sessionLoopState, 2) == 1)
        {
            _sharedReadLoopMetadata?.Clear();
            _sharedReadLoopMetadata = null;
            _sessionLoopCompleted.TrySetResult();
        }
    }

    internal bool MarkReady(SharpLinkAuthenticationContext? authenticationContext)
    {
        var defaultCallContext = new SharpLinkCallContextSnapshot(Session.Id, authenticationContext);
        Volatile.Write(ref _authenticationContext, authenticationContext);
        Volatile.Write(ref _defaultCallContext, defaultCallContext);
        if (Interlocked.CompareExchange(
                ref _lifecycleState,
                (int)ServerConnectionLifecycleState.Ready,
                (int)ServerConnectionLifecycleState.Handshaking) ==
            (int)ServerConnectionLifecycleState.Handshaking)
        {
            return true;
        }

        Volatile.Write(ref _authenticationContext, null);
        Volatile.Write(ref _defaultCallContext, null);
        return false;
    }

    internal bool TryRecordAcceptedRequest(long requestId)
    {
        if (LifecycleState != ServerConnectionLifecycleState.Ready)
            return false;

        Volatile.Write(ref _lastAcceptedRequestId, requestId);
        return LifecycleState == ServerConnectionLifecycleState.Ready;
    }

    internal bool TryAcquireCall(int maxConcurrentCalls)
    {
        if (LifecycleState != ServerConnectionLifecycleState.Ready)
            return false;

        if (Interlocked.Increment(ref _activeCalls) > maxConcurrentCalls)
        {
            Interlocked.Decrement(ref _activeCalls);
            return false;
        }

        if (LifecycleState == ServerConnectionLifecycleState.Ready)
            return true;

        Interlocked.Decrement(ref _activeCalls);
        return false;
    }

    internal void ReleaseCall()
    {
        var remaining = Interlocked.Decrement(ref _activeCalls);
        if (remaining < 0)
            throw new InvalidOperationException("Server connection active call count underflowed.");
        if (remaining == 0 && LifecycleState >= ServerConnectionLifecycleState.Draining)
            _callsDrained.TrySetResult();
    }

#if DEBUG
    /// <summary>
    /// Deterministic UnitTests-only seam for the exact local-to-global admission
    /// transfer. Release builds omit both this method and the nullable observer.
    /// </summary>
    internal void NotifyAfterLocalCallAdmissionForTesting()
        => _afterLocalCallAdmission?.Invoke();
#endif

    internal ValueTask<ServiceLease> AcquireServiceAsync(
        ServiceRegistration registration,
        SharpLinkDynamicModuleLease moduleLease)
        => AcquireServiceAsync(
            registration,
            moduleLease,
            generatedBridge: null,
            requestId: 0);

    internal ValueTask<ServiceLease> AcquireServiceAsync(
        ServiceRegistration registration,
        SharpLinkDynamicModuleLease moduleLease,
        IRpcGeneratedServerBridge? generatedBridge,
        long requestId)
    {
        if (LifecycleState != ServerConnectionLifecycleState.Ready)
        {
            moduleLease.Dispose();
            return ValueTask.FromException<ServiceLease>(new SharpLinkException(
                SharpLinkErrorCode.Unavailable,
                "RPC connection is draining."));
        }
        if (_services.TryGetValue(registration, out var existing))
            return AwaitConnectionServiceAsync(registration, existing, moduleLease);

        var candidate = new ConnectionServiceEntry(registration, generatedBridge, requestId);
        var selected = _services.GetOrAdd(registration, candidate);
        return AwaitConnectionServiceAsync(registration, selected, moduleLease);
    }

    internal async ValueTask DisposeServiceAsync(ServiceRegistration registration)
    {
        if (!_services.TryGetValue(registration, out var service))
            return;
        try
        {
            await service.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            _services.TryRemove(
                new KeyValuePair<ServiceRegistration, ConnectionServiceEntry>(registration, service));
        }
    }

    private async ValueTask<ServiceLease> AwaitConnectionServiceAsync(
        ServiceRegistration registration,
        ConnectionServiceEntry entry,
        SharpLinkDynamicModuleLease moduleLease)
    {
        try
        {
            var service = await entry.GetServiceAsync().ConfigureAwait(false);
            return new ServiceLease(service.Service, moduleLease: moduleLease);
        }
        catch
        {
            _services.TryRemove(
                new KeyValuePair<ServiceRegistration, ConnectionServiceEntry>(registration, entry));
            moduleLease.Dispose();
            throw;
        }
    }

    internal ServerConnectionDiagnosticSnapshot CaptureStopDiagnostics(int maximumCalls)
    {
        var entries = new ServerCallCancellationLease[maximumCalls];
        var count = CallCancellations.CopyEntries(
            entries,
            static (requestId, state) => state.CaptureLease(requestId));
        var calls = new List<ServerCallDiagnosticSnapshot>(count);
        for (var index = 0; index < count; index++)
        {
            var callLease = entries[index];
            if (!callLease.TryAcquire())
                continue;
            try
            {
                var call = callLease.State;
                calls.Add(new ServerCallDiagnosticSnapshot(
                    callLease.RequestId,
                    call.Reason.ToString(),
                    call.Deadline.Timestamp));
            }
            finally
            {
                callLease.ReleaseUse();
            }
        }

        return new ServerConnectionDiagnosticSnapshot(
            Session.Id,
            LifecycleState.ToString(),
            ActiveCalls,
            Session.StreamManager.ActiveStreamCount,
            calls);
    }

    internal void MarkDraining()
    {
        while (true)
        {
            var current = Volatile.Read(ref _lifecycleState);
            if (current >= (int)ServerConnectionLifecycleState.Draining)
                return;
            if (Interlocked.CompareExchange(
                    ref _lifecycleState,
                    (int)ServerConnectionLifecycleState.Draining,
                    current) == current)
            {
                Session.MarkDraining();
                if (ActiveCalls == 0)
                    _callsDrained.TrySetResult();
                return;
            }
        }
    }

    internal ValueTask CloseAsync()
    {
        if (Interlocked.Exchange(ref _closeStarted, 1) != 0)
            return new ValueTask(_sessionCompleted.Task);

        return new ValueTask(CloseCoreAsync());
    }

    private async Task CloseCoreAsync()
    {
        MarkDraining();
        List<Exception>? failures = null;
        try
        {
            _connectionCancellation.Cancel();
        }
        catch (Exception exception)
        {
            (failures ??= []).Add(exception);
        }

        // Stop stream dispatch and the send pump before joining the read loop. The loop can
        // itself be awaiting bounded stream delivery; completing those dispatchers releases
        // it without completing or reclaiming its active PipeReader buffer.
        Session.BeginShutdown();

        try
        {
            // Cancellation is normally sufficient, but CancelPendingRead also wakes custom
            // PipeReader implementations that do not complete a pending read from the token.
            // It does not release an already returned ReadResult; the session loop still owns
            // that buffer until it calls AdvanceTo and publishes completion below.
            Session.Input.CancelPendingRead();
        }
        catch (Exception exception) when (exception is ObjectDisposedException or InvalidOperationException)
        {
        }
        catch (Exception exception)
        {
            (failures ??= []).Add(exception);
        }

        if (Volatile.Read(ref _sessionLoopState) == 1)
            await _sessionLoopCompleted.Task.ConfigureAwait(false);

        // The receive loop cannot publish another grant. Drop idle binding references
        // now, even when a retired connection still owns an unrelated physical call.
        NStudyBindings.Close();

        try
        {
            await Session.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            (failures ??= []).Add(exception);
        }
        finally
        {
            if (ActiveCalls == 0)
                _callsDrained.TrySetResult();
            Interlocked.Exchange(ref _lifecycleState, (int)ServerConnectionLifecycleState.Closed);
            Volatile.Write(ref _authenticationContext, null);
            Volatile.Write(ref _defaultCallContext, null);
            _serviceCleanupTask = CleanupServicesWhenCallsDrainAsync();
            if (failures is null)
                _sessionCompleted.TrySetResult();
            else if (failures.Count == 1)
                _sessionCompleted.TrySetException(failures[0]);
            else
                _sessionCompleted.TrySetException(new AggregateException(failures));
        }

        if (failures is { Count: 1 })
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failures[0]).Throw();
        if (failures is not null)
            throw new AggregateException(failures);
    }

    private async Task CleanupServicesWhenCallsDrainAsync()
    {
        await _callsDrained.Task.ConfigureAwait(false);
        List<Exception>? failures = null;
        foreach (var registration in _services.Keys)
        {
            try
            {
                await DisposeServiceAsync(registration).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                (failures ??= []).Add(exception);
            }
        }
        _services.Clear();
        try
        {
            DeadlineScheduler.Dispose();
        }
        catch (Exception exception)
        {
            (failures ??= []).Add(exception);
        }
        try
        {
            _connectionCancellation.Dispose();
        }
        catch (Exception exception)
        {
            (failures ??= []).Add(exception);
        }

        if (failures is { Count: 1 })
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failures[0]).Throw();
        if (failures is not null)
            throw new AggregateException(failures);
    }

    private sealed class ConnectionServiceEntry
    {
        private readonly Lazy<Task<ConnectionServiceInstance>> _instance;
        private readonly Lock _disposeGate = new();
        private Task? _disposeTask;

        internal ConnectionServiceEntry(
            ServiceRegistration registration,
            IRpcGeneratedServerBridge? generatedBridge,
            long requestId)
            => _instance = new Lazy<Task<ConnectionServiceInstance>>(
                () => registration.CreateConnectionServiceAsync(generatedBridge, requestId).AsTask(),
                LazyThreadSafetyMode.ExecutionAndPublication);

        internal Task<ConnectionServiceInstance> GetServiceAsync() => _instance.Value;

        internal Task DisposeAsync()
        {
            lock (_disposeGate)
                return _disposeTask ??= DisposeCoreAsync();
        }

        private async Task DisposeCoreAsync()
        {
            if (!_instance.IsValueCreated)
                return;
            ConnectionServiceInstance instance;
            try
            {
                instance = await _instance.Value.ConfigureAwait(false);
            }
            catch
            {
                // Failed activation created no service instance. Acquisition evicts
                // the entry so cleanup must not replay the constructor exception.
                return;
            }
            await instance.DisposeAsync().ConfigureAwait(false);
        }
    }
}
