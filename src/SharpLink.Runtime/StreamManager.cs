namespace SharpLink.Runtime;

/// <summary>Provides concurrent request-scoped routing for active RPC streams.</summary>
internal sealed partial class StreamManager
{
    private StripedLongMap<RequestDispatchers>? _dispatchersByRequestId;
    private readonly RuntimeConcurrencyOptions _concurrencyOptions;
    private readonly Lock _dispatchersInitializationGate = new();
    private readonly Action<long, ushort, int>? _acceptBytes;
    private readonly Action<long, ushort, int>? _bytesConsumed;
    private readonly Action<long, ushort>? _streamCompleted;
    private readonly int _maxActiveStreams;
    private readonly Action<Exception>? _activeStreamCapacityExceeded;
    private long _droppedStreamFrames;
    private int _activeStreamCount;
    private Termination? _termination;

    /// <summary>Creates a stream manager with default concurrency settings.</summary>
    internal StreamManager() : this(new RuntimeConcurrencyOptions())
    {
    }

    /// <summary>Creates a stream manager with explicit concurrency settings.</summary>
    /// <param name="concurrencyOptions">The stripe and sizing policy for active stream lookup.</param>
    internal StreamManager(RuntimeConcurrencyOptions concurrencyOptions)
        : this(concurrencyOptions, null, null, null)
    {
    }

    internal StreamManager(
        RuntimeConcurrencyOptions concurrencyOptions,
        Action<long, ushort, int>? acceptBytes,
        Action<long, ushort, int>? bytesConsumed,
        Action<long, ushort>? streamCompleted)
        : this(
            concurrencyOptions,
            acceptBytes,
            bytesConsumed,
            streamCompleted,
            int.MaxValue,
            activeStreamCapacityExceeded: null)
    {
    }

    internal StreamManager(
        RuntimeConcurrencyOptions concurrencyOptions,
        Action<long, ushort, int>? acceptBytes,
        Action<long, ushort, int>? bytesConsumed,
        Action<long, ushort>? streamCompleted,
        int maxActiveStreams,
        Action<Exception>? activeStreamCapacityExceeded)
    {
        ArgumentNullException.ThrowIfNull(concurrencyOptions);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxActiveStreams);
        _concurrencyOptions = concurrencyOptions.CloneValidated();
        _acceptBytes = acceptBytes;
        _bytesConsumed = bytesConsumed;
        _streamCompleted = streamCompleted;
        _maxActiveStreams = maxActiveStreams;
        _activeStreamCapacityExceeded = activeStreamCapacityExceeded;
    }

    // Preserve the exact member referenced by the 3.0.0 Client and Server binaries.
    internal void Register(long requestId, ushort streamId, IStreamDispatcher dispatcher)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        var termination = Volatile.Read(ref _termination);
        if (termination is not null)
        {
            dispatcher.Complete(termination.Exception);
            return;
        }

        var routes = GetOrCreateDispatchersByRequestId();
        var requestDispatchers = BeginRegistration(routes, requestId);
        try
        {
            if (dispatcher is not DiscardingStreamDispatcher &&
                requestDispatchers.TryAttachPreAdmission(streamId, dispatcher, out var completed))
            {
                if (completed is not null)
                    Unregister(requestId, streamId, requestDispatchers, completed);
                return;
            }

            RegisterNewRoute(requestId, streamId, dispatcher, ignoreExisting: false, requestDispatchers);
        }
        finally
        {
            requestDispatchers.RemoveIfEmpty(routes, requestId, endRegistration: true);
        }
    }

    private static RequestDispatchers BeginRegistration(StripedLongMap<RequestDispatchers> routes, long requestId)
    {
        RequestDispatchers requestDispatchers;
        do
        {
            requestDispatchers = routes.GetOrAdd(requestId, static _ => new RequestDispatchers());
        } while (!requestDispatchers.TryBeginRegistration());
        return requestDispatchers;
    }

    private static DispatcherEntry BindNewRoute(ushort streamId, IStreamDispatcher dispatcher)
    {
        var entry = streamId == SecondInputStreamId
            ? new SecondInputEntry(dispatcher)
            : new DispatcherEntry(dispatcher);
        if (dispatcher is not IStreamDispatchLease lease)
            return entry;
        try
        {
            if (lease.TryBindDispatchState(entry))
                return entry;
        }
        catch
        {
            // A binding that throws may have captured this exact state.
            entry.Detach();
            throw;
        }
        // A declined binding still belongs to a different registration.
        throw new InvalidOperationException("Stream dispatcher is already registered.");
    }

    private void RegisterNewRoute(
        long requestId,
        ushort streamId,
        IStreamDispatcher dispatcher,
        bool ignoreExisting,
        RequestDispatchers requestDispatchers)
    {
        // Claim the lease before any rejection callback. A duplicate pooled
        // dispatcher must not be completed on behalf of the rejected request.
        var entry = BindNewRoute(streamId, dispatcher);
        if (Interlocked.Increment(ref _activeStreamCount) > _maxActiveStreams)
        {
            Interlocked.Decrement(ref _activeStreamCount);
            try
            {
                // The previous input's cleanup may have replaced this request or
                // filled a missing slot. Only a current reservation can fault the session.
                if (!requestDispatchers.CanReserveRoute(streamId, ignoreExisting, out var terminal))
                {
                    if (!ignoreExisting)
                        dispatcher.Complete(terminal);
                    return;
                }

                var exception = new SharpLinkException(
                    SharpLinkErrorCode.ResourceExhausted,
                    $"Active inbound stream routes exceeded the per-connection limit of {_maxActiveStreams}.");
                try { dispatcher.Complete(exception); }
                finally { _activeStreamCapacityExceeded?.Invoke(exception); }
                if (!ignoreExisting)
                    throw exception;
                return;
            }
            finally { entry.Detach(); }
        }

        IStreamConsumptionAwareDispatcher? configured = null;
        var published = false;
        var drained = false;
        Exception? error = null;
        try
        {
            SharpLinkTelemetry.AddActiveStreams(1);
            configured = dispatcher as IStreamConsumptionAwareDispatcher;
            configured?.SetBytesConsumedCallback(_bytesConsumed, requestId, streamId);
            published = requestDispatchers.TryRegister(streamId, entry, out drained, out error);
            if (!published && !drained && !ignoreExisting)
                throw new InvalidOperationException("The stream is already registered.");
        }
        finally
        {
            if (!published)
            {
                Interlocked.Decrement(ref _activeStreamCount);
                try
                {
                    SharpLinkTelemetry.AddActiveStreams(-1);
                    // Release quota before a terminal callback can register a replacement.
                    if (drained)
                        dispatcher.Complete(error);
                }
                finally
                {
                    try { configured?.SetBytesConsumedCallback(null, 0, 0); }
                    finally { entry.Detach(); }
                }
            }
        }

        if (published && Volatile.Read(ref _termination) is { } termination)
            CompleteTerminatedRegistration(requestId, streamId, requestDispatchers, entry, termination.Exception);
    }

    /// <inheritdoc />
    internal void Unregister(long requestId, ushort streamId)
    {
        var dispatchersByRequestId = Volatile.Read(ref _dispatchersByRequestId);
        if (dispatchersByRequestId is null ||
            !dispatchersByRequestId.TryGetValue(requestId, out var requestDispatchers))
        {
            return;
        }

        Unregister(requestId, streamId, requestDispatchers, expected: null);
    }

    private void Unregister(long requestId, ushort streamId, RequestDispatchers requestDispatchers,
        DispatcherEntry? expected)
    {
        if (requestDispatchers.TryRemove(streamId, out var entry, expected))
        {
            var dispatcher = entry.Dispatcher;
            SharpLinkTelemetry.AddActiveStreams(-1);
            Interlocked.Decrement(ref _activeStreamCount);
            try
            {
                // A stable inbound route may still have a typed child owned by replay/consumer
                // after the parent entry is removed. Preserve that child's callback so buffered
                // late credit can reach the receive-flow tombstone until the child is disposed.
                if (dispatcher is IStreamConsumptionAwareDispatcher consumptionAware &&
                    dispatcher is not PreAdmissionStreamDispatcher)
                {
                    consumptionAware.SetBytesConsumedCallback(null, 0, 0);
                }
                PublishReceiveTerminal(requestId, streamId, entry);
            }
            finally
            {
                DetachAndRemoveEmptyRequest(requestId, requestDispatchers, entry);
            }
        }
    }

    /// <inheritdoc />
    internal ValueTask DispatchChunkAsync(long requestId, ushort streamId, ReadOnlySequence<byte> payload)
    {
        TryDispatchChunk(requestId, streamId, payload, out var dispatch);
        return dispatch;
    }

    internal bool TryDispatchChunk(
        long requestId, ushort streamId, ReadOnlySequence<byte> payload, out ValueTask dispatch)
    {
        var dispatchersByRequestId = Volatile.Read(ref _dispatchersByRequestId);
        if (dispatchersByRequestId is not null &&
            dispatchersByRequestId.TryGetValue(requestId, out var requestDispatchers) &&
            requestDispatchers.TryAcquire(streamId, out var entry))
        {
            var pending = false;
            try
            {
                ThrowIfPeerTerminal(entry);
                var dispatcher = entry.Dispatcher;
                var encodedByteCount = Math.Max(1, checked((int)payload.Length));
                if (_acceptBytes is not null && dispatcher is IStreamConsumptionAwareDispatcher consumptionAware)
                {
                    _acceptBytes(requestId, streamId, encodedByteCount);
                    dispatch = CompleteDispatch(ref pending,
                        entry,
                        dispatcher is IStreamDispatchLease leased
                            ? leased.DispatchAcquiredAsync(payload, encodedByteCount)
                            : consumptionAware.DispatchAsync(payload, encodedByteCount));
                    return true;
                }

                dispatch = CompleteDispatch(ref pending,
                    entry,
                    dispatcher is IStreamDispatchLease dispatchLease
                        ? dispatchLease.DispatchAcquiredAsync(payload, encodedByteCount)
                        : dispatcher.DispatchAsync(payload));
                return true;
            }
            finally
            {
                if (!pending)
                    entry.Release();
            }
        }

        RecordUnroutedStreamData();
        dispatch = ValueTask.CompletedTask;
        return false;
    }

    private static void ThrowIfPeerTerminal(DispatcherEntry entry)
    {
        if (entry.PeerTerminalReceived)
        {
            throw new SharpLinkProtocolViolationException(
                ProtocolViolationReason.ProtocolState,
                "StreamData was received after the peer completed the stream.");
        }
    }

    private static ValueTask CompleteDispatch(ref bool pending, DispatcherEntry entry, ValueTask dispatch)
    {
        if (dispatch.IsCompletedSuccessfully)
        {
            dispatch.GetAwaiter().GetResult();
            return ValueTask.CompletedTask;
        }
        // The caller releases synchronously in finally unless the awaiter takes
        // ownership. A throwing release callback must never release the lease twice.
        pending = true;
        return AwaitDispatchAsync(entry, dispatch);
    }

    private static async ValueTask AwaitDispatchAsync(DispatcherEntry entry, ValueTask dispatch)
    {
        try
        {
            await dispatch.ConfigureAwait(false);
        }
        finally
        {
            entry.Release();
        }
    }

    /// <inheritdoc />
    internal void CompleteStream(long requestId, ushort streamId, Exception? exception)
        => CompleteStreamCore(requestId, streamId, exception, peerTerminal: false);

    /// <summary>
    /// Records an actual peer StreamComplete independently from local completion/error state.
    /// A retained OneWay route may stay registered after this point so local abandonment can
    /// dispose its typed child, while receive-flow terminal state is published immediately.
    /// </summary>
    internal void CompletePeerStream(long requestId, ushort streamId, Exception? exception)
        => CompleteStreamCore(requestId, streamId, exception, peerTerminal: true);

    private void CompleteStreamCore(long requestId, ushort streamId, Exception? exception, bool peerTerminal)
    {
        var routes = Volatile.Read(ref _dispatchersByRequestId);
        if (routes is null || !routes.TryGetValue(requestId, out var request) ||
            request.GetForCompletion(streamId) is not { } captured)
            return;

        // Keep a single identity through peer marking, retention and removal. A callback
        // can drain the request and install a new route using the same numeric IDs.
        var mailbox = captured.Dispatcher as PreAdmissionStreamDispatcher;
        if (peerTerminal || mailbox is not null)
        {
            if (captured.TryAcquire())
            {
                var retained = false;
                IStreamDispatcher? child = null;
                try
                {
                    if (peerTerminal)
                        captured.MarkPeerTerminalReceived();
                    retained = mailbox is not null && mailbox.TryBeginRetainedCompletion(exception, out child);
                }
                finally
                {
                    // Child completion may synchronously join the request. Its own mailbox
                    // lease keeps it alive after releasing the parent dispatch count.
                    try { captured.Release(); }
                    finally
                    {
                        if (child is not null)
                            mailbox!.CompleteAttachedDispatcher(child, exception);
                    }
                }
                if (retained)
                {
                    if (peerTerminal)
                        PublishReceiveTerminal(requestId, streamId, captured);
                    return;
                }
            }
            else if (peerTerminal)
                return;
        }

        if (!request.TryRemove(streamId, out var entry, captured))
            return;

        SharpLinkTelemetry.AddActiveStreams(-1);
        Interlocked.Decrement(ref _activeStreamCount);
        try
        {
            entry.Dispatcher.Complete(exception);
            PublishReceiveTerminal(requestId, streamId, entry);
        }
        finally
        {
            DetachAndRemoveEmptyRequest(requestId, request, entry);
        }
    }

    /// <summary>
    /// Closes a locally terminated receive stream and waits for dispatches that acquired the
    /// entry before it was closed. The final receive-credit flush therefore precedes a caller's
    /// Cancel frame without blocking the normal no-dispatch completion path.
    /// </summary>
    internal ValueTask CompleteStreamAfterDispatchesAsync(
        long requestId,
        ushort streamId,
        Exception? exception)
        => CompleteStreamAfterDispatchesAsync(requestId, streamId, exception, preserveCredit: false);

    internal ValueTask CompleteStreamAfterDispatchesAsync(
        long requestId, ushort streamId, Exception? exception, bool preserveCredit)
    {
        var dispatchersByRequestId = Volatile.Read(ref _dispatchersByRequestId);
        if (dispatchersByRequestId is null ||
            !dispatchersByRequestId.TryGetValue(requestId, out var requestDispatchers) ||
            !requestDispatchers.TryRemove(streamId, out var entry))
        {
            return ValueTask.CompletedTask;
        }

        SharpLinkTelemetry.AddActiveStreams(-1);
        Interlocked.Decrement(ref _activeStreamCount);
        try
        {
            entry.Dispatcher.Complete(exception);
        }
        catch
        {
            DetachAndRemoveEmptyRequest(requestId, requestDispatchers, entry);
            throw;
        }
        if (!entry.HasActiveDispatches)
        {
            FinalizeLocallyTerminatedStream(requestId, streamId, requestDispatchers, entry, preserveCredit);
            return ValueTask.CompletedTask;
        }

        return AwaitDispatchesAndFinalizeAsync(
            requestId,
            streamId,
            requestDispatchers,
            entry,
            preserveCredit);
    }

    private async ValueTask AwaitDispatchesAndFinalizeAsync(
        long requestId,
        ushort streamId,
        RequestDispatchers requestDispatchers,
        DispatcherEntry entry,
        bool preserveCredit)
    {
        await entry.WaitForDispatchesDrainedAsync().ConfigureAwait(false);
        FinalizeLocallyTerminatedStream(requestId, streamId, requestDispatchers, entry, preserveCredit);
    }

    private void FinalizeLocallyTerminatedStream(
        long requestId,
        ushort streamId,
        RequestDispatchers requestDispatchers,
        DispatcherEntry entry,
        bool preserveCredit)
    {
        try
        {
            // With an earlier receive failure the dispatcher still needs the live
            // credit callback to finish delivery or discard unread items after detach.
            if (!preserveCredit && entry.Dispatcher is IStreamConsumptionAwareDispatcher consumptionAware)
                consumptionAware.SetBytesConsumedCallback(null, 0, 0);
            PublishReceiveTerminal(requestId, streamId, entry);
        }
        finally
        {
            DetachAndRemoveEmptyRequest(requestId, requestDispatchers, entry);
        }
    }

    /// <inheritdoc />
    internal void CompleteAll(Exception? exception)
    {
        var termination = new Termination(exception);
        if (Interlocked.CompareExchange(ref _termination, termination, null) is not null)
            return;

        var dispatchersByRequestId = Volatile.Read(ref _dispatchersByRequestId);
        if (dispatchersByRequestId is null)
            return;

        List<Exception>? failures = null;
        var completed = 0;
        foreach (var requestDispatchers in dispatchersByRequestId.DrainValues())
            completed += requestDispatchers.CompleteAll(exception, ref failures);
        SharpLinkTelemetry.AddActiveStreams(-completed);
        Interlocked.Add(ref _activeStreamCount, -completed);
        ThrowCompletionFailures(failures);
    }

    private static void ThrowCompletionFailures(List<Exception>? failures)
    {
        if (failures is { Count: 1 })
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failures[0]).Throw();
        if (failures is not null)
            throw new AggregateException(failures);
    }

    internal void ReservePreAdmissionStreams(
        long requestId,
        int streamCount,
        SharpLinkBufferWriterPool buffers,
        Func<int, bool> reserveBytes,
        Action<int> releaseBytes,
        Action capacityExceeded,
        Func<ReadOnlySequence<byte>, PreAdmissionDecodedPayload>? decodeCompressed = null,
        bool retainUntilLocalCompletion = false,
        StreamTerminalOwner retainedInputOwner = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(streamCount);
        for (var index = 1; index <= streamCount; index++)
        {
            Register(
                requestId,
                checked((ushort)index),
                new PreAdmissionStreamDispatcher(
                    buffers,
                    reserveBytes,
                    releaseBytes,
                    capacityExceeded,
                    decodeCompressed,
                    retainUntilLocalCompletion,
                    retainedInputOwner: retainedInputOwner));
        }
    }

    /// <summary>
    /// Transitions already-installed inbound routes to discard mode without creating a route when
    /// no stable route exists. This is the local-completion path for OneWay calls.
    /// </summary>
    internal void AbandonExistingRequestStreams(long requestId, int streamCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(streamCount);
        var routes = Volatile.Read(ref _dispatchersByRequestId);
        if (routes is null || !routes.TryGetValue(requestId, out var request))
            return;
        AbandonInputs(requestId, request, streamCount, installMissing: false);
    }

    internal void DrainRejectedRequestStreams(long requestId, int streamCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(streamCount);
        if (streamCount == 0 || IsTerminated)
            return;

        // A callback from the first input may replace the entire request. Keep
        // every sibling and fallback discard route bound to the same generation.
        var routes = GetOrCreateDispatchersByRequestId();
        var request = BeginRegistration(routes, requestId);
        try
        {
            AbandonInputs(requestId, request, streamCount, installMissing: true);
        }
        finally
        {
            request.RemoveIfEmpty(routes, requestId, endRegistration: true);
        }
    }

    private void AbandonInputs(long requestId, RequestDispatchers request, int count, bool installMissing)
    {
        var inputs = request.CaptureInputsForAbandonment(count);
        List<Exception>? failures = null;
        for (var index = 0; index < inputs.Length; index++)
        {
            var captured = inputs[index];
            try
            {
                if (captured.StreamId == 0)
                {
                    var streamId = checked((ushort)(index + 1));
                    if (installMissing && request.CanReserveRoute(streamId, ignoreExisting: true, out _))
                        RegisterNewRoute(requestId, streamId, new DiscardingStreamDispatcher(),
                            ignoreExisting: true, request);
                    continue;
                }

                AbandonCapturedInput(requestId, request, captured, ref failures);
            }
            catch (Exception failure)
            {
                (failures ??= []).Add(failure);
            }
        }
        ThrowCompletionFailures(failures);
    }

    private void AbandonCapturedInput(long requestId, RequestDispatchers request,
        RequestDrainEntry captured, ref List<Exception>? failures)
    {
        if (captured.Entry.Dispatcher is not PreAdmissionStreamDispatcher mailbox ||
            !captured.Entry.TryAcquire())
            return;

        bool abandon;
        bool peerTerminal;
        try
        {
            abandon = mailbox.TryBeginRouteAbandon();
            peerTerminal = captured.Entry.PeerTerminalReceived;
        }
        finally
        {
            // Refund and disposal callbacks may synchronously join the parent.
            try { captured.Entry.Release(); }
            catch (Exception failure) { (failures ??= []).Add(failure); }
        }

        try
        {
            if (abandon)
                mailbox.FinishRouteAbandon();
        }
        catch (Exception failure) { (failures ??= []).Add(failure); }
        finally
        {
            if (peerTerminal)
                Unregister(requestId, captured.StreamId, request, captured.Entry);
        }
    }

    internal bool TryDispatchPreAdmissionCompressed(
        long requestId,
        ushort streamId,
        ReadOnlySequence<byte> wirePayload,
        int originalByteCount,
        out ValueTask dispatch)
        => TryDispatchPreAdmissionCompressed(
            requestId, streamId, wirePayload, originalByteCount, out dispatch, out _);

    internal bool TryDispatchPreAdmissionCompressed(
        long requestId,
        ushort streamId,
        ReadOnlySequence<byte> wirePayload,
        int originalByteCount,
        out ValueTask dispatch,
        out bool hasRoute)
    {
        var dispatchersByRequestId = Volatile.Read(ref _dispatchersByRequestId);
        if (dispatchersByRequestId is null ||
            !dispatchersByRequestId.TryGetValue(requestId, out var requestDispatchers) ||
            !requestDispatchers.TryAcquire(streamId, out var entry))
        {
            dispatch = default;
            hasRoute = false;
            return false;
        }

        hasRoute = true;
        var pending = false;
        try
        {
            ThrowIfPeerTerminal(entry);
            if (entry.Dispatcher is PreAdmissionStreamDispatcher preAdmission &&
                (preAdmission.HasCompressedDecoder || preAdmission.IsDiscarding))
            {
                _acceptBytes?.Invoke(requestId, streamId, originalByteCount);
                ValueTask received;
                try
                {
                    received = preAdmission.DispatchCompressedAsync(wirePayload, originalByteCount);
                }
                catch (SharpLinkException exception) when (
                    exception.Code is SharpLinkErrorCode.DataLoss or SharpLinkErrorCode.Internal)
                {
                    // Report a provider failure after handing the accounted frame back to the
                    // caller. Its mailbox already returned the bytes; do not drain it twice.
                    dispatch = ValueTask.FromException(exception);
                    return true;
                }
                dispatch = CompleteDispatch(ref pending, entry, received);
                return true;
            }
            if (entry.Dispatcher is DiscardingStreamDispatcher discarding)
            {
                _acceptBytes?.Invoke(requestId, streamId, originalByteCount);
                dispatch = CompleteDispatch(ref pending,
                    entry,
                    discarding.DispatchAsync(wirePayload, originalByteCount));
                return true;
            }

            dispatch = default;
            return false;
        }
        finally
        {
            if (!pending)
                entry.Release();
        }
    }

    private void CompleteTerminatedRegistration(
        long requestId,
        ushort streamId,
        RequestDispatchers requestDispatchers,
        DispatcherEntry expected,
        Exception? exception)
    {
        if (!requestDispatchers.TryRemove(streamId, out var entry, expected))
            return;

        SharpLinkTelemetry.AddActiveStreams(-1);
        Interlocked.Decrement(ref _activeStreamCount);
        try
        {
            entry.Dispatcher.Complete(exception);
            PublishReceiveTerminal(requestId, streamId, entry);
        }
        finally
        {
            DetachAndRemoveEmptyRequest(requestId, requestDispatchers, entry);
        }
    }

    private void PublishReceiveTerminal(long requestId, ushort streamId, DispatcherEntry entry)
    {
        if (entry.TryPublishReceiveTerminal())
            _streamCompleted?.Invoke(requestId, streamId);
    }

    private StripedLongMap<RequestDispatchers> GetOrCreateDispatchersByRequestId()
    {
        var dispatchersByRequestId = Volatile.Read(ref _dispatchersByRequestId);
        if (dispatchersByRequestId is not null)
            return dispatchersByRequestId;

        lock (_dispatchersInitializationGate)
        {
            dispatchersByRequestId = Volatile.Read(ref _dispatchersByRequestId);
            if (dispatchersByRequestId is not null)
                return dispatchersByRequestId;

            StreamManagerTestHooks.BeforeRoutingMapInitialize?.Invoke();
            dispatchersByRequestId = new StripedLongMap<RequestDispatchers>(_concurrencyOptions);
            Volatile.Write(ref _dispatchersByRequestId, dispatchersByRequestId);
            return dispatchersByRequestId;
        }
    }

    internal long DroppedStreamFrames => Volatile.Read(ref _droppedStreamFrames);
    internal void RecordUnroutedStreamData() => Interlocked.Increment(ref _droppedStreamFrames);
    internal int ActiveStreamCount => Volatile.Read(ref _activeStreamCount);
    internal bool IsTerminated => Volatile.Read(ref _termination) is not null;
    internal bool HasMaterializedRoutingState => Volatile.Read(ref _dispatchersByRequestId) is not null;

    /// <summary>
    /// Validates business-stream accounting at a lifecycle or test boundary. Dispatcher-entry
    /// dispatch leases have a separate encoded state machine and are intentionally not folded
    /// into this count.
    /// </summary>
    internal void AssertAccountingInvariant()
    {
        if (ActiveStreamCount < 0)
            throw new InvalidOperationException("Stream manager active stream count became negative.");
    }

    private void DetachAndRemoveEmptyRequest(
        long requestId, RequestDispatchers requestDispatchers, DispatcherEntry entry)
    {
        try { entry.Detach(); }
        finally
        {
            var routes = Volatile.Read(ref _dispatchersByRequestId);
            if (routes is not null)
                requestDispatchers.RemoveIfEmpty(routes, requestId);
        }
    }

    private sealed class Termination(Exception? exception)
    {
        internal Exception? Exception { get; } = exception;
    }

    private readonly record struct RequestDrainEntry(ushort StreamId, DispatcherEntry Entry);

    private sealed partial class RequestDispatchers
    {
        private DispatcherEntry? _defaultDispatcher;
        private object NamedRouteGate => this;
        private int _registrations;
        private bool _removedEmpty;
        private bool _drained;

        // A lookup may return a container just before its last sibling unregisters.
        // Retry only an empty eviction. A request drain instead owns the terminal
        // result of any registration already holding this exact container.
        internal bool TryBeginRegistration()
        {
            lock (NamedRouteGate)
            {
                if (_removedEmpty)
                    return false;
                _registrations++;
                return true;
            }
        }

        internal void RemoveIfEmpty(StripedLongMap<RequestDispatchers> routes, long requestId,
            bool endRegistration = false)
        {
            lock (NamedRouteGate)
            {
                if (endRegistration)
                    _registrations--;
                if (_registrations == 0 && !_drained && !_removedEmpty &&
                    _defaultDispatcher is null &&
                    _namedRoutes is null or Dictionary<ushort, DispatcherEntry> { Count: 0 })
                {
                    // The map never enters a request gate while holding a stripe.
                    _removedEmpty = routes.TryRemove(requestId, this);
                }
            }
        }

        public bool TryAttachPreAdmission(
            ushort streamId,
            IStreamDispatcher dispatcher,
            out DispatcherEntry? completed)
        {
            completed = null;
            if (!TryAcquire(streamId, out var entry))
                return false;
            var mailbox = entry.Dispatcher as PreAdmissionStreamDispatcher;
            bool alreadyCompleted;
            try
            {
                if (mailbox is null || !mailbox.TryBeginAttach(dispatcher, out alreadyCompleted))
                    return false;
            }
            finally
            {
                entry.Release();
            }

            // The mailbox owns attachment until replay finishes. A synchronous terminal
            // callback during replay can safely join the parent request at this point.
            mailbox.FinishAttach(dispatcher);
            if (alreadyCompleted)
                completed = entry;
            return true;
        }

        public DispatcherEntry? GetForCompletion(ushort streamId)
        {
            if (streamId == 0)
                return Volatile.Read(ref _defaultDispatcher);
            lock (NamedRouteGate)
                return GetNamedUnderGate(streamId);
        }

        public bool TryAcquire(ushort streamId, out DispatcherEntry entry)
        {
            if (streamId != 0)
            {
                lock (NamedRouteGate)
                {
                    var namedEntry = GetNamedUnderGate(streamId);
                    if (namedEntry is not null && namedEntry.TryAcquire())
                    {
                        entry = namedEntry;
                        return true;
                    }
                    entry = null!;
                    return false;
                }
            }

            var defaultEntry = Volatile.Read(ref _defaultDispatcher);
            if (defaultEntry is not null && defaultEntry.TryAcquire())
            {
                entry = defaultEntry;
                return true;
            }

            entry = null!;
            return false;
        }

        public bool TryRemove(ushort streamId, out DispatcherEntry entry, DispatcherEntry? expected = null)
        {
            if (streamId == 0)
            {
                var removed = expected is null
                    ? Interlocked.Exchange(ref _defaultDispatcher, null)
                    : Interlocked.CompareExchange(ref _defaultDispatcher, null, expected);
                if (removed is null || (expected is not null && !ReferenceEquals(removed, expected)))
                {
                    entry = default!;
                    return false;
                }

                removed.Close();
                entry = removed;
                return true;
            }

            lock (NamedRouteGate)
            {
                if (RemoveNamedUnderGate(streamId, expected) is { } removed)
                {
                    removed.Close();
                    entry = removed;
                    return true;
                }
                entry = default!;
                return false;
            }
        }

        public int CompleteAll(Exception? exception, ref List<Exception>? failures)
        {
            var entries = TakeAllForDrain(exception);
            for (var index = 0; index < entries.Length; index++)
                CompleteEntry(entries[index].Entry, exception, ref failures);
            return entries.Length;
        }

        private static void CompleteEntry(
            DispatcherEntry entry,
            Exception? exception,
            ref List<Exception>? failures)
        {
            try
            {
                entry.Dispatcher.Complete(exception);
            }
            catch (Exception completionException)
            {
                (failures ??= []).Add(completionException);
            }
            try
            {
                entry.Detach();
            }
            catch (Exception detachException)
            {
                (failures ??= []).Add(detachException);
            }
        }
    }

    private class DispatcherEntry : IStreamDispatchState
    {
        private const int ClosedMask = int.MinValue;
        private const int CountMask = int.MaxValue;
        private int _state;

        // Independent, monotonic signals. Never overwrite a concurrent terminal
        // or detach notification, and leave the full dispatch count available.
        private const int PeerTerminal = 1;
        private const int ReceiveTerminalPublished = 2;
        private const int Detached = 4;
        private const int DrainedNotified = 8;
        private const int CancellationClaimed = 16;
        private const int LateAbandonmentAllowed = 32;
        private int _signals;

        // Lazily shares the distinct drain/detach completions without growing common entries.
        private DispatcherEntryCompletions? _completions;

        internal DispatcherEntry(IStreamDispatcher dispatcher)
            => Dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));

        internal IStreamDispatcher Dispatcher { get; }

        public bool HasActiveDispatches => (Volatile.Read(ref _state) & CountMask) != 0;

        public bool IsDetached => (Volatile.Read(ref _signals) & Detached) != 0;

        internal bool PeerTerminalReceived => (Volatile.Read(ref _signals) & PeerTerminal) != 0;

        internal void MarkPeerTerminalReceived()
            => Interlocked.Or(ref _signals, PeerTerminal);

        public bool TryClaimCancellation()
            => (Interlocked.Or(ref _signals, CancellationClaimed) & CancellationClaimed) == 0;

        public void AllowLateAbandonment() => Interlocked.Or(ref _signals, LateAbandonmentAllowed);

        public bool TryClaimLateAbandonment()
            => (Dispatcher is not IStreamLocalAbortDispatcher ||
                (Volatile.Read(ref _signals) & LateAbandonmentAllowed) != 0) && TryClaimCancellation();

        internal bool TryPublishReceiveTerminal()
            => (Interlocked.Or(ref _signals, ReceiveTerminalPublished) & ReceiveTerminalPublished) == 0;

        internal bool TryAcquire()
        {
            while (true)
            {
                var state = Volatile.Read(ref _state);
                if ((state & ClosedMask) != 0 || (state & CountMask) == CountMask)
                    return false;
                if (Interlocked.CompareExchange(ref _state, state + 1, state) != state)
                    continue;

                return true;
            }
        }

        internal void Release()
        {
            var state = Interlocked.Decrement(ref _state);
            if ((state & CountMask) == CountMask)
                throw new InvalidOperationException("Stream dispatcher lease underflowed.");
            if ((state & ClosedMask) != 0 && (state & CountMask) == 0)
                FinishLastDispatch();
        }

        private void FinishLastDispatch()
        {
            var signaled = false;
            try
            {
                Volatile.Read(ref _completions)?.SignalDispatchesDrained();
                signaled = true;
            }
            finally
            {
                if (IsDetached)
                {
                    // A deferred terminal can fault. Still release the lease once,
                    // preserving the terminal fault if the lease callback also fails.
                    try { NotifyDrainedOnce(); }
                    catch (Exception) when (!signaled) { }
                }
            }
        }

        public ValueTask WaitForDispatchesDrainedAsync()
        {
            if (!HasActiveDispatches)
                return ValueTask.CompletedTask;

            var completions = GetOrCreateCompletions();
            if (!HasActiveDispatches)
            {
                completions.SignalDispatchesDrained();
                return ValueTask.CompletedTask;
            }

            return completions.WaitForDispatchesDrainedAsync();
        }

        public void AfterDispatchesDrained(Action action)
        {
            var completions = GetOrCreateCompletions();
            completions.SetAfterDispatchesDrained(action);
            if (!HasActiveDispatches)
                completions.SignalDispatchesDrained();
        }

        public ValueTask WaitForDetachedAsync(CancellationToken cancellationToken)
        {
            if (IsDetached)
                return ValueTask.CompletedTask;

            var completions = GetOrCreateCompletions();
            if (IsDetached)
            {
                completions.SignalDetached();
                return ValueTask.CompletedTask;
            }

            return completions.WaitForDetachedAsync(cancellationToken);
        }

        public void Close()
        {
            while (true)
            {
                var state = Volatile.Read(ref _state);
                if ((state & ClosedMask) != 0)
                    return;
                if (Interlocked.CompareExchange(ref _state, state | ClosedMask, state) == state)
                    return;
            }
        }

        internal void Detach()
        {
            Close();
            if ((Interlocked.Or(ref _signals, Detached) & Detached) != 0)
                return;
            Volatile.Read(ref _completions)?.SignalDetached();
            if (!HasActiveDispatches)
                NotifyDrainedOnce();
        }

        private void NotifyDrainedOnce()
        {
            // Detach and the last Release can both see a closed, idle entry. Only
            // one may notify the dispatcher, which could be rented again immediately.
            if (Dispatcher is IStreamDispatchLease lease &&
                (Interlocked.Or(ref _signals, DrainedNotified) & DrainedNotified) == 0)
                lease.OnDispatchesDrained();
        }

        private DispatcherEntryCompletions GetOrCreateCompletions()
        {
            var completions = Volatile.Read(ref _completions);
            if (completions is not null)
                return completions;

            var created = new DispatcherEntryCompletions();
            return Interlocked.CompareExchange(ref _completions, created, null) ?? created;
        }

        private sealed class DispatcherEntryCompletions
        {
            private int _dispatchesDrainedSignaled;
            private int _detachedSignaled;
            private Action? _afterDispatchesDrained;
            private TaskCompletionSource? _dispatchesDrainedCompletion;
            private TaskCompletionSource? _detachedCompletion;

            internal void SignalDispatchesDrained()
            {
                if (Interlocked.Exchange(ref _dispatchesDrainedSignaled, 1) == 0)
                    Volatile.Read(ref _dispatchesDrainedCompletion)?.TrySetResult();
                Interlocked.Exchange(ref _afterDispatchesDrained, null)?.Invoke();
            }

            internal void SetAfterDispatchesDrained(Action action)
            {
                Volatile.Write(ref _afterDispatchesDrained, action);
                if (Volatile.Read(ref _dispatchesDrainedSignaled) != 0)
                    Interlocked.Exchange(ref _afterDispatchesDrained, null)?.Invoke();
            }

            internal void SignalDetached()
            {
                if (Interlocked.Exchange(ref _detachedSignaled, 1) == 0)
                    Volatile.Read(ref _detachedCompletion)?.TrySetResult();
            }

            internal ValueTask WaitForDispatchesDrainedAsync()
            {
                if (Volatile.Read(ref _dispatchesDrainedSignaled) != 0)
                    return ValueTask.CompletedTask;

                var completion = GetOrCreateCompletion(ref _dispatchesDrainedCompletion);
                if (Volatile.Read(ref _dispatchesDrainedSignaled) != 0)
                    completion.TrySetResult();
                return new ValueTask(completion.Task);
            }

            internal ValueTask WaitForDetachedAsync(CancellationToken cancellationToken)
            {
                if (Volatile.Read(ref _detachedSignaled) != 0)
                    return ValueTask.CompletedTask;

                var completion = GetOrCreateCompletion(ref _detachedCompletion);
                if (Volatile.Read(ref _detachedSignaled) != 0)
                    completion.TrySetResult();
                return cancellationToken.CanBeCanceled
                    ? new ValueTask(completion.Task.WaitAsync(cancellationToken))
                    : new ValueTask(completion.Task);
            }

            private static TaskCompletionSource GetOrCreateCompletion(
                ref TaskCompletionSource? completion)
            {
                var existing = Volatile.Read(ref completion);
                if (existing is not null)
                    return existing;

                var created = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                return Interlocked.CompareExchange(ref completion, created, null) ?? created;
            }
        }
    }
}

internal sealed class DiscardingStreamDispatcher : IStreamConsumptionAwareDispatcher
{
    private Action<long, ushort, int>? _bytesConsumed;
    private long _requestId;
    private ushort _streamId;

    public ValueTask DispatchAsync(ReadOnlySequence<byte> payload)
        => DispatchAsync(payload, Math.Max(1, checked((int)payload.Length)));

    public ValueTask DispatchAsync(ReadOnlySequence<byte> payload, int encodedByteCount)
    {
        _ = payload;
        _bytesConsumed?.Invoke(_requestId, _streamId, encodedByteCount);
        return ValueTask.CompletedTask;
    }

    public void Complete(bool isError, string? errorMessage)
    {
        _ = isError;
        _ = errorMessage;
    }

    public void Complete(Exception? exception) => _ = exception;

    public void SetBytesConsumedCallback(
        Action<long, ushort, int>? callback,
        long requestId,
        ushort streamId)
    {
        _bytesConsumed = callback;
        _requestId = requestId;
        _streamId = streamId;
    }
}

internal static class StreamManagerTestHooks
{
    [ThreadStatic]
    private static Action? s_beforeRoutingMapInitialize;

    internal static Action? BeforeRoutingMapInitialize
    {
        get => s_beforeRoutingMapInitialize;
        set => s_beforeRoutingMapInitialize = value;
    }
}
