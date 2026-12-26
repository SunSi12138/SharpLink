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

    /// <inheritdoc />
    internal void Register(long requestId, ushort streamId, IStreamDispatcher dispatcher)
        => Register(requestId, streamId, dispatcher, ignoreExisting: false);

    private void Register(
        long requestId,
        ushort streamId,
        IStreamDispatcher dispatcher,
        bool ignoreExisting,
        int inputCount = 0)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        var termination = Volatile.Read(ref _termination);
        if (termination is not null)
        {
            dispatcher.Complete(termination.Exception);
            return;
        }

        var requestDispatchers = GetOrCreateDispatchersByRequestId().GetOrAdd(
            requestId,
            static _ => new RequestDispatchers());
        if (dispatcher is not DiscardingStreamDispatcher &&
            requestDispatchers.TryAttachPreAdmission(streamId, dispatcher, out var alreadyCompleted))
        {
            if (alreadyCompleted)
                Unregister(requestId, streamId);
            return;
        }

        var activeStreamCount = Interlocked.Increment(ref _activeStreamCount);
        if (activeStreamCount > _maxActiveStreams)
        {
            Interlocked.Decrement(ref _activeStreamCount);
            var exception = new SharpLinkException(
                SharpLinkErrorCode.ResourceExhausted,
                $"Active inbound stream routes exceeded the per-connection limit of {_maxActiveStreams}.");
            try
            {
                dispatcher.Complete(exception);
            }
            finally
            {
                RemoveEmptyRequest(requestId, requestDispatchers);
                _activeStreamCapacityExceeded?.Invoke(exception);
            }
            if (ignoreExisting)
                return;
            throw exception;
        }

        SharpLinkTelemetry.AddActiveStreams(1);
        if (dispatcher is IStreamConsumptionAwareDispatcher consumptionAware)
            consumptionAware.SetBytesConsumedCallback(_bytesConsumed, requestId, streamId);
        if (!requestDispatchers.TryRegister(streamId, dispatcher, inputCount))
        {
            if (dispatcher is IStreamConsumptionAwareDispatcher failedRegistration)
                failedRegistration.SetBytesConsumedCallback(null, 0, 0);
            SharpLinkTelemetry.AddActiveStreams(-1);
            Interlocked.Decrement(ref _activeStreamCount);
            RemoveEmptyRequest(requestId, requestDispatchers);
            if (ignoreExisting)
                return;
            throw new InvalidOperationException("The stream is already registered.");
        }

        termination = Volatile.Read(ref _termination);
        if (termination is not null)
        {
            CompleteTerminatedRegistration(
                requestId,
                streamId,
                requestDispatchers,
                termination.Exception);
        }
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

        if (requestDispatchers.TryRemove(streamId, out var entry))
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
                entry.Detach();
                RemoveEmptyRequest(requestId, requestDispatchers);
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
            try
            {
                ThrowIfPeerTerminal(entry);
                var dispatcher = entry.Dispatcher;
                var encodedByteCount = Math.Max(1, checked((int)payload.Length));
                if (_acceptBytes is not null && dispatcher is IStreamConsumptionAwareDispatcher consumptionAware)
                {
                    _acceptBytes(requestId, streamId, encodedByteCount);
                    dispatch = CompleteDispatch(
                        entry,
                        dispatcher is IStreamDispatchLease leased
                            ? leased.DispatchAcquiredAsync(payload, encodedByteCount)
                            : consumptionAware.DispatchAsync(payload, encodedByteCount));
                    return true;
                }

                dispatch = CompleteDispatch(
                    entry,
                    dispatcher is IStreamDispatchLease dispatchLease
                        ? dispatchLease.DispatchAcquiredAsync(payload, encodedByteCount)
                        : dispatcher.DispatchAsync(payload));
                return true;
            }
            catch
            {
                entry.Release();
                throw;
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

    private static ValueTask CompleteDispatch(DispatcherEntry entry, ValueTask dispatch)
    {
        if (dispatch.IsCompletedSuccessfully)
        {
            entry.Release();
            return ValueTask.CompletedTask;
        }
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
    {
        var dispatchersByRequestId = Volatile.Read(ref _dispatchersByRequestId);
        if (dispatchersByRequestId is null ||
            !dispatchersByRequestId.TryGetValue(requestId, out var requestDispatchers))
        {
            return;
        }

        if (requestDispatchers.TryCompleteRetainedRoute(streamId, exception, out _))
            return;

        if (requestDispatchers.TryRemove(streamId, out var entry))
        {
            var dispatcher = entry.Dispatcher;
            SharpLinkTelemetry.AddActiveStreams(-1);
            Interlocked.Decrement(ref _activeStreamCount);
            try
            {
                dispatcher.Complete(exception);
                PublishReceiveTerminal(requestId, streamId, entry);
            }
            finally
            {
                entry.Detach();
                RemoveEmptyRequest(requestId, requestDispatchers);
            }
        }
    }

    /// <summary>
    /// Records an actual peer StreamComplete independently from local completion/error state.
    /// A retained OneWay route may stay registered after this point so local abandonment can
    /// dispose its typed child, while receive-flow terminal state is published immediately.
    /// </summary>
    internal void CompletePeerStream(long requestId, ushort streamId, Exception? exception)
    {
        var dispatchersByRequestId = Volatile.Read(ref _dispatchersByRequestId);
        if (dispatchersByRequestId is null ||
            !dispatchersByRequestId.TryGetValue(requestId, out var requestDispatchers) ||
            !requestDispatchers.TryMarkPeerTerminal(streamId))
        {
            return;
        }

        if (requestDispatchers.TryCompleteRetainedRoute(streamId, exception, out var retainedEntry))
        {
            PublishReceiveTerminal(requestId, streamId, retainedEntry);
            return;
        }

        if (requestDispatchers.TryRemove(streamId, out var entry))
        {
            var dispatcher = entry.Dispatcher;
            SharpLinkTelemetry.AddActiveStreams(-1);
            Interlocked.Decrement(ref _activeStreamCount);
            try
            {
                dispatcher.Complete(exception);
                PublishReceiveTerminal(requestId, streamId, entry);
            }
            finally
            {
                entry.Detach();
                RemoveEmptyRequest(requestId, requestDispatchers);
            }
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
            entry.Detach();
            RemoveEmptyRequest(requestId, requestDispatchers);
            throw;
        }
        if (!entry.HasActiveDispatches)
        {
            FinalizeLocallyTerminatedStream(requestId, streamId, requestDispatchers, entry);
            return ValueTask.CompletedTask;
        }

        return AwaitDispatchesAndFinalizeAsync(
            requestId,
            streamId,
            requestDispatchers,
            entry);
    }

    private async ValueTask AwaitDispatchesAndFinalizeAsync(
        long requestId,
        ushort streamId,
        RequestDispatchers requestDispatchers,
        DispatcherEntry entry)
    {
        await entry.WaitForDispatchesDrainedAsync().ConfigureAwait(false);
        FinalizeLocallyTerminatedStream(requestId, streamId, requestDispatchers, entry);
    }

    private void FinalizeLocallyTerminatedStream(
        long requestId,
        ushort streamId,
        RequestDispatchers requestDispatchers,
        DispatcherEntry entry)
    {
        try
        {
            if (entry.Dispatcher is IStreamConsumptionAwareDispatcher consumptionAware)
                consumptionAware.SetBytesConsumedCallback(null, 0, 0);
            PublishReceiveTerminal(requestId, streamId, entry);
        }
        finally
        {
            entry.Detach();
            RemoveEmptyRequest(requestId, requestDispatchers);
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
                    retainedInputOwner: retainedInputOwner),
                ignoreExisting: false,
                inputCount: streamCount);
        }
    }

    /// <summary>
    /// Transitions already-installed inbound routes to discard mode without creating a route when
    /// no stable route exists. This is the local-completion path for OneWay calls.
    /// </summary>
    internal void AbandonExistingRequestStreams(long requestId, int streamCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(streamCount);
        for (var index = 1; index <= streamCount; index++)
            _ = TryAbandonExistingStream(requestId, checked((ushort)index));
    }

    internal void DrainRejectedRequestStreams(long requestId, int streamCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(streamCount);
        for (var index = 1; index <= streamCount; index++)
        {
            var streamId = checked((ushort)index);
            if (TryAbandonExistingStream(requestId, streamId))
                continue;
            Register(
                requestId,
                streamId,
                new DiscardingStreamDispatcher(),
                ignoreExisting: true,
                inputCount: streamCount);
        }
    }

    private bool TryAbandonExistingStream(long requestId, ushort streamId)
    {
        var dispatchersByRequestId = Volatile.Read(ref _dispatchersByRequestId);
        if (dispatchersByRequestId is null ||
            !dispatchersByRequestId.TryGetValue(requestId, out var requestDispatchers) ||
            !requestDispatchers.TryAbandonInboundRoute(streamId, out var peerTerminalReceived))
        {
            return false;
        }

        if (peerTerminalReceived)
            Unregister(requestId, streamId);
        return true;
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
                    entry.Release();
                    dispatch = ValueTask.FromException(exception);
                    return true;
                }
                dispatch = CompleteDispatch(entry, received);
                return true;
            }
            if (entry.Dispatcher is DiscardingStreamDispatcher discarding)
            {
                _acceptBytes?.Invoke(requestId, streamId, originalByteCount);
                dispatch = CompleteDispatch(
                    entry,
                    discarding.DispatchAsync(wirePayload, originalByteCount));
                return true;
            }

            entry.Release();
            dispatch = default;
            return false;
        }
        catch
        {
            entry.Release();
            throw;
        }
    }

    private void CompleteTerminatedRegistration(
        long requestId,
        ushort streamId,
        RequestDispatchers requestDispatchers,
        Exception? exception)
    {
        if (!requestDispatchers.TryRemove(streamId, out var entry))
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
            entry.Detach();
            RemoveEmptyRequest(requestId, requestDispatchers);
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

    private void RemoveEmptyRequest(long requestId, RequestDispatchers requestDispatchers)
    {
        var dispatchersByRequestId = Volatile.Read(ref _dispatchersByRequestId);
        if (requestDispatchers.IsEmpty && dispatchersByRequestId is not null)
            dispatchersByRequestId.TryRemove(requestId, requestDispatchers);
    }

    private sealed class Termination(Exception? exception)
    {
        internal Exception? Exception { get; } = exception;
    }

    private readonly record struct RequestDrainEntry(ushort StreamId, DispatcherEntry Entry);

    private sealed partial class RequestDispatchers
    {
        private const ushort FirstInputStreamId = 1;
        private const ushort SecondInputStreamId = 2;
        private DispatcherEntry? _defaultDispatcher;
        private object NamedRouteGate => this;

        // Generated inputs start at 1. Neither a default nor a single-input request pays
        // for sibling storage. A second generated input keeps both original entries here
        // until a different ID requires promotion to the general map.
        private object? _namedRoutes;

        private sealed class InputPair(DispatcherEntry first, DispatcherEntry second)
        {
            internal DispatcherEntry? First = first;
            internal readonly DispatcherEntry Second = second;
        }

        private DispatcherEntry? GetNamedUnderGate(ushort streamId)
            => _namedRoutes switch
            {
                DispatcherEntry first when streamId == FirstInputStreamId => first,
                InputPair pair when streamId == FirstInputStreamId => pair.First,
                InputPair pair when streamId == SecondInputStreamId => pair.Second,
                Dictionary<ushort, DispatcherEntry> named => named.GetValueOrDefault(streamId),
                _ => null
            };

        private DispatcherEntry? RemoveNamedUnderGate(ushort streamId, DispatcherEntry? expected = null)
        {
            if (_namedRoutes is InputPair pair)
            {
                var entry = GetNamedUnderGate(streamId);
                if (entry is null || (expected is not null && !ReferenceEquals(entry, expected)))
                    return null;
                if (streamId == FirstInputStreamId)
                    pair.First = null;
                else
                    _namedRoutes = pair.First;
                return entry;
            }
            if (_namedRoutes is Dictionary<ushort, DispatcherEntry> named)
            {
                if (expected is not null && !ReferenceEquals(named.GetValueOrDefault(streamId), expected))
                    return null;
                return named.Remove(streamId, out var entry) ? entry : null;
            }

            if (streamId != FirstInputStreamId || _namedRoutes is not DispatcherEntry first ||
                (expected is not null && !ReferenceEquals(first, expected)))
                return null;
            _namedRoutes = null;
            return first;
        }

        public bool TryRegister(ushort streamId, IStreamDispatcher dispatcher, int inputCount)
        {
            if (streamId == 0)
            {
                var entry = new DispatcherEntry(dispatcher);
                return Interlocked.CompareExchange(ref _defaultDispatcher, entry, null) is null;
            }

            lock (NamedRouteGate)
            {
                if (GetNamedUnderGate(streamId) is not null)
                    return false;
                var entry = new DispatcherEntry(dispatcher);
                if (_namedRoutes is null && streamId == FirstInputStreamId)
                {
                    _namedRoutes = entry;
                    return true;
                }
                // Skip the intermediate pair if this reservation already needs a larger map.
                if (inputCount <= 2 && streamId == SecondInputStreamId && _namedRoutes is DispatcherEntry first)
                {
                    _namedRoutes = new InputPair(first, entry);
                    return true;
                }
                if (_namedRoutes is InputPair pair && streamId == FirstInputStreamId)
                {
                    pair.First = entry;
                    return true;
                }
                if (_namedRoutes is not Dictionary<ushort, DispatcherEntry> named)
                {
                    named = new();
                    if (GetNamedUnderGate(FirstInputStreamId) is { } existing)
                        named.Add(FirstInputStreamId, existing);
                    if (_namedRoutes is InputPair inputs)
                        named.Add(SecondInputStreamId, inputs.Second);
                    named.Add(streamId, entry);
                    _namedRoutes = named;
                }
                else
                {
                    named.Add(streamId, entry);
                }
                return true;
            }
        }

        public bool TryAttachPreAdmission(
            ushort streamId,
            IStreamDispatcher dispatcher,
            out bool alreadyCompleted)
        {
            alreadyCompleted = false;
            if (streamId == 0)
            {
                var entry = Volatile.Read(ref _defaultDispatcher);
                if (entry?.Dispatcher is not PreAdmissionStreamDispatcher preAdmission ||
                    !entry.TryAcquire())
                {
                    return false;
                }
                try
                {
                    if (!preAdmission.TryBeginAttach(dispatcher, out alreadyCompleted))
                        return false;
                    preAdmission.FinishAttach(dispatcher);
                    return true;
                }
                finally
                {
                    entry.Release();
                }
            }

            DispatcherEntry? acquiredEntry;
            PreAdmissionStreamDispatcher? acquiredPreAdmission;
            lock (NamedRouteGate)
            {
                var entry = GetNamedUnderGate(streamId);
                if (entry?.Dispatcher is not PreAdmissionStreamDispatcher preAdmission ||
                    !entry.TryAcquire())
                {
                    return false;
                }
                if (!preAdmission.TryBeginAttach(dispatcher, out alreadyCompleted))
                {
                    entry.Release();
                    return false;
                }
                acquiredEntry = entry;
                acquiredPreAdmission = preAdmission;
            }
            try
            {
                acquiredPreAdmission.FinishAttach(dispatcher);
                return true;
            }
            finally
            {
                acquiredEntry.Release();
            }
        }

        public bool TryAbandonInboundRoute(ushort streamId, out bool peerTerminalReceived)
        {
            peerTerminalReceived = false;
            if (streamId == 0)
            {
                var entry = Volatile.Read(ref _defaultDispatcher);
                if (entry?.Dispatcher is not PreAdmissionStreamDispatcher preAdmission ||
                    !entry.TryAcquire())
                {
                    return false;
                }
                try
                {
                    preAdmission.Abandon(out _);
                    peerTerminalReceived = entry.PeerTerminalReceived;
                    return true;
                }
                finally
                {
                    entry.Release();
                }
            }

            DispatcherEntry? acquiredEntry;
            PreAdmissionStreamDispatcher? acquiredPreAdmission;
            lock (NamedRouteGate)
            {
                var entry = GetNamedUnderGate(streamId);
                if (entry?.Dispatcher is not PreAdmissionStreamDispatcher preAdmission ||
                    !entry.TryAcquire())
                {
                    return false;
                }
                acquiredEntry = entry;
                acquiredPreAdmission = preAdmission;
            }
            try
            {
                acquiredPreAdmission.Abandon(out _);
                peerTerminalReceived = acquiredEntry.PeerTerminalReceived;
                return true;
            }
            finally
            {
                acquiredEntry.Release();
            }
        }

        public bool TryMarkPeerTerminal(ushort streamId)
        {
            if (streamId == 0)
            {
                var entry = Volatile.Read(ref _defaultDispatcher);
                if (entry is null || !entry.TryAcquire())
                    return false;
                try
                {
                    entry.MarkPeerTerminalReceived();
                    return true;
                }
                finally
                {
                    entry.Release();
                }
            }

            DispatcherEntry? acquiredEntry;
            lock (NamedRouteGate)
            {
                var entry = GetNamedUnderGate(streamId);
                if (entry is null || !entry.TryAcquire())
                    return false;
                acquiredEntry = entry;
            }
            try
            {
                acquiredEntry.MarkPeerTerminalReceived();
                return true;
            }
            finally
            {
                acquiredEntry.Release();
            }
        }

        public bool TryCompleteRetainedRoute(
            ushort streamId,
            Exception? exception,
            out DispatcherEntry entry)
        {
            if (streamId == 0)
            {
                var found = Volatile.Read(ref _defaultDispatcher);
                if (found?.Dispatcher is PreAdmissionStreamDispatcher preAdmission &&
                    preAdmission.TryCompleteAndRetain(exception))
                {
                    entry = found;
                    return true;
                }
                entry = null!;
                return false;
            }

            lock (NamedRouteGate)
            {
                var found = GetNamedUnderGate(streamId);
                if (found?.Dispatcher is PreAdmissionStreamDispatcher preAdmission &&
                    preAdmission.TryCompleteAndRetain(exception))
                {
                    entry = found;
                    return true;
                }
                entry = null!;
                return false;
            }
        }

        public bool TryGetPreAdmission(
            ushort streamId,
            out PreAdmissionStreamDispatcher dispatcher)
        {
            if (streamId == 0)
            {
                var found = Volatile.Read(ref _defaultDispatcher)?.Dispatcher as
                    PreAdmissionStreamDispatcher;
                dispatcher = found!;
                return found is not null;
            }
            lock (NamedRouteGate)
            {
                var found = GetNamedUnderGate(streamId)?.Dispatcher as PreAdmissionStreamDispatcher;
                dispatcher = found!;
                return found is not null;
            }
        }

        public bool TryGetDiscarding(
            ushort streamId,
            out DiscardingStreamDispatcher dispatcher)
        {
            if (streamId == 0)
            {
                var found = Volatile.Read(ref _defaultDispatcher)?.Dispatcher as
                    DiscardingStreamDispatcher;
                dispatcher = found!;
                return found is not null;
            }
            lock (NamedRouteGate)
            {
                var found = GetNamedUnderGate(streamId)?.Dispatcher as DiscardingStreamDispatcher;
                dispatcher = found!;
                return found is not null;
            }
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

        public bool TryRemove(ushort streamId, out DispatcherEntry entry)
        {
            if (streamId == 0)
            {
                var removed = Interlocked.Exchange(ref _defaultDispatcher, null);
                if (removed is null)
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
                if (RemoveNamedUnderGate(streamId) is { } removed)
                {
                    removed.Close();
                    entry = removed;
                    return true;
                }
                entry = default!;
                return false;
            }
        }

        public RequestDrainEntries TakeAllForDrain()
        {
            var defaultDispatcher = Interlocked.Exchange(ref _defaultDispatcher, null);
            defaultDispatcher?.Close();

            lock (NamedRouteGate)
            {
                var inputs = _namedRoutes as InputPair;
                var first = _namedRoutes as DispatcherEntry ?? inputs?.First;
                var named = _namedRoutes as Dictionary<ushort, DispatcherEntry>;
                var count = (defaultDispatcher is null ? 0 : 1) + (first is null ? 0 : 1) +
                    (inputs is null ? 0 : 1) + (named?.Count ?? 0);
                var entries = new RequestDrainEntries(count);
                var index = 0;
                if (defaultDispatcher is not null)
                    entries[index++] = new RequestDrainEntry(0, defaultDispatcher);
                if (first is not null)
                {
                    first.Close();
                    entries[index++] = new RequestDrainEntry(FirstInputStreamId, first);
                    _namedRoutes = null;
                }
                if (inputs is not null)
                {
                    inputs.Second.Close();
                    entries[index] = new RequestDrainEntry(SecondInputStreamId, inputs.Second);
                    _namedRoutes = null;
                }
                else if (named is not null)
                {
                    foreach (var pair in named)
                    {
                        pair.Value.Close();
                        entries[index++] = new RequestDrainEntry(pair.Key, pair.Value);
                    }
                    named.Clear();
                }
                return entries;
            }
        }

        public int CompleteAll(Exception? exception, ref List<Exception>? failures)
        {
            var defaultDispatcher = Interlocked.Exchange(ref _defaultDispatcher, null);
            if (defaultDispatcher is not null)
            {
                defaultDispatcher.Close();
                CompleteEntry(defaultDispatcher, exception, ref failures);
            }
            var count = defaultDispatcher is null ? 0 : 1;

            DispatcherEntry? first = null;
            DispatcherEntry? second = null;
            DispatcherEntry[] entries = [];
            lock (NamedRouteGate)
            {
                if (_namedRoutes is DispatcherEntry inline)
                {
                    first = inline;
                    _namedRoutes = null;
                }
                else if (_namedRoutes is InputPair inputs)
                {
                    first = inputs.First;
                    second = inputs.Second;
                    _namedRoutes = null;
                }
                else if (_namedRoutes is Dictionary<ushort, DispatcherEntry> named)
                {
                    entries = [.. named.Values];
                    named.Clear();
                }
            }
            if (first is not null)
            {
                first.Close();
                CompleteEntry(first, exception, ref failures);
                count++;
            }
            if (second is not null)
            {
                second.Close();
                CompleteEntry(second, exception, ref failures);
                count++;
            }
            foreach (var entry in entries)
            {
                entry.Close();
                CompleteEntry(entry, exception, ref failures);
            }
            return count + entries.Length;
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

        public bool IsEmpty
        {
            get
            {
                if (Volatile.Read(ref _defaultDispatcher) is not null)
                    return false;
                lock (NamedRouteGate)
                    return _defaultDispatcher is null &&
                        _namedRoutes is null or Dictionary<ushort, DispatcherEntry> { Count: 0 };
            }
        }
    }

    private sealed class DispatcherEntry : IStreamDispatchState
    {
        private const int ClosedMask = int.MinValue;
        private const int CountMask = int.MaxValue;
        private int _state;
        private int _detached;
        private int _receiveTerminalPublished;
        private int _peerTerminalReceived;
        // Lazily shares the distinct drain/detach completions without growing common entries.
        private DispatcherEntryCompletions? _completions;

        internal DispatcherEntry(IStreamDispatcher dispatcher)
        {
            Dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
            if (dispatcher is IStreamDispatchLease lease)
                lease.BindDispatchState(this);
        }

        internal IStreamDispatcher Dispatcher { get; }

        public bool HasActiveDispatches => (Volatile.Read(ref _state) & CountMask) != 0;

        public bool IsDetached => Volatile.Read(ref _detached) != 0;

        internal bool PeerTerminalReceived => Volatile.Read(ref _peerTerminalReceived) != 0;

        internal void MarkPeerTerminalReceived()
            => Volatile.Write(ref _peerTerminalReceived, 1);

        internal bool TryPublishReceiveTerminal()
            => Interlocked.CompareExchange(ref _receiveTerminalPublished, 1, 0) == 0;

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
            {
                Volatile.Read(ref _completions)?.SignalDispatchesDrained();
                if (IsDetached && Dispatcher is IStreamDispatchLease lease)
                    lease.OnDispatchesDrained();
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
            if (Interlocked.Exchange(ref _detached, 1) != 0)
                return;
            Volatile.Read(ref _completions)?.SignalDetached();
            if (!HasActiveDispatches && Dispatcher is IStreamDispatchLease lease)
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
