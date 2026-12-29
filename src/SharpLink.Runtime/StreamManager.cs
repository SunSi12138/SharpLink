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
        if (dispatcher is PreAdmissionStreamDispatcher input)
        {
            input.BindRoute(streamId);
            return input;
        }
        var entry = streamId == SecondInputStreamId
            ? new SecondInputEntry(dispatcher)
            : new DirectEntry(dispatcher);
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

    // Registration still pins this physical dispatcher. A racing completion
    // may already have detached its entry and even installed a replacement.
    internal void UnregisterAbortedOutput(long requestId, IStreamDispatcher dispatcher)
    {
        var routes = Volatile.Read(ref _dispatchersByRequestId);
        if (routes is not null && routes.TryGetValue(requestId, out var request) &&
            request.GetForCompletion(0) is { } entry && ReferenceEquals(entry.Dispatcher, dispatcher))
            Unregister(requestId, 0, request, entry);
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

        CompleteCapturedStream(requestId, streamId, request, captured, exception, peerTerminal);
    }

    private void CompleteCapturedStream(long requestId, ushort streamId, RequestDispatchers request,
        DispatcherEntry captured, Exception? exception, bool peerTerminal, bool afterIngress = false)
    {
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
                    if (peerTerminal && !afterIngress)
                    {
                        if (!captured.MarkPeerTerminalReceived())
                            return;
                        // Raw retention and credit admission can run callbacks before
                        // the item has acquired a typed operation. Reject late frames
                        // now, but keep the FIFO marker behind the in-flight ingress.
                        if (mailbox is not null && captured.HasOtherDispatches)
                        {
                            DeferMailboxTerminal(requestId, streamId, request, captured, exception);
                            return;
                        }
                    }
                    retained = mailbox is not null && mailbox.TryBeginRetainedCompletion(exception, out child);
                }
                finally
                {
                    // Consumer completion may synchronously join this request.
                    // Keep its operation pinned after releasing the wire lookup.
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
        if (peerTerminal && entry.HasActiveDispatches)
            DeferPeerCompletion(requestId, streamId, request, entry, exception);
        else
            CompleteRemovedStream(requestId, streamId, request, entry, exception);
    }

    // Allocate only for an overlapping EOF. Retained routes remain open for
    // activation and local disposal, so their final detach is too late to wait for.
    private void DeferMailboxTerminal(long requestId, ushort streamId, RequestDispatchers request,
        DispatcherEntry captured, Exception? exception)
        => captured.DeferPeerTerminal(() => CompleteCapturedStream(
            requestId, streamId, request, captured, exception, peerTerminal: true, afterIngress: true));

    // A peer EOF is ordered behind every previously admitted StreamData.
    // Keep the entry pinned to its original request even if its slot is reused.
    // Only an overlapping EOF needs the callback and its capture.
    private void DeferPeerCompletion(long requestId, ushort streamId, RequestDispatchers request,
        DispatcherEntry entry, Exception? exception)
        => entry.AfterDispatchesDrained(() => CompleteRemovedStream(requestId, streamId, request, entry, exception));

    private void CompleteRemovedStream(long requestId, ushort streamId, RequestDispatchers request,
        DispatcherEntry entry, Exception? exception)
    {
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
            if (!preserveCredit && entry is not PreAdmissionStreamDispatcher &&
                entry.Dispatcher is IStreamConsumptionAwareDispatcher consumptionAware)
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
        CompleteRemovedStream(requestId, streamId, requestDispatchers, entry, exception);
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
