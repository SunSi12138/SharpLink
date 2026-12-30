namespace SharpLink.Runtime;

internal sealed partial class PooledAsyncStreamDispatcher<T>
{
    private PooledAsyncStreamDispatcher()
    {
        _waitSource = new ManualResetValueTaskSourceCore<bool>
        {
            RunContinuationsAsynchronously = true
        };
        _consumerSegment = _firstSegment;
        _producerSegment = _firstSegment;
    }

    /// <summary>Rents a dispatcher using a codec from the supplied runtime context.</summary>
    /// <param name="enumerationToken">Cancels local stream consumption.</param>
    /// <param name="codecProvider">The required instance-owned codec provider.</param>
    /// <returns>A reset dispatcher that must be asynchronously disposed.</returns>
    public static PooledAsyncStreamDispatcher<T> Rent(
        CancellationToken enumerationToken,
        IRpcCodecProvider codecProvider)
        => Rent(enumerationToken, codecProvider, payloadNullable: false);

    /// <summary>Rents a dispatcher using a codec provider and explicit payload nullability.</summary>
    /// <param name="enumerationToken">Cancels local stream consumption.</param>
    /// <param name="codecProvider">The required instance-owned codec provider.</param>
    /// <param name="payloadNullable">Whether the wire contract permits a null item.</param>
    /// <returns>A reset dispatcher that must be asynchronously disposed.</returns>
    public static PooledAsyncStreamDispatcher<T> Rent(
        CancellationToken enumerationToken,
        IRpcCodecProvider codecProvider,
        bool payloadNullable)
    {
        ArgumentNullException.ThrowIfNull(codecProvider);
        return Rent(enumerationToken, codecProvider.GetCodec<T>(), payloadNullable);
    }

    /// <summary>Rents a dispatcher using a specific item codec.</summary>
    /// <param name="enumerationToken">Cancels local stream consumption.</param>
    /// <param name="codec">The item codec.</param>
    /// <returns>A reset dispatcher that must be asynchronously disposed.</returns>
    public static PooledAsyncStreamDispatcher<T> Rent(
        CancellationToken enumerationToken,
        IRpcCodec<T> codec)
        => Rent(enumerationToken, codec, payloadNullable: false);

    /// <summary>Rents a dispatcher using a specific item codec and explicit payload nullability.</summary>
    /// <param name="enumerationToken">Cancels local stream consumption.</param>
    /// <param name="codec">The item codec.</param>
    /// <param name="payloadNullable">Whether the wire contract permits a null item.</param>
    /// <returns>A reset dispatcher that must be asynchronously disposed.</returns>
    public static PooledAsyncStreamDispatcher<T> Rent(
        CancellationToken enumerationToken,
        IRpcCodec<T> codec,
        bool payloadNullable)
        => Rent(enumerationToken, codec, payloadNullable, physicalOwner: null);

    internal static PooledAsyncStreamDispatcher<T> Rent(
        CancellationToken enumerationToken, IRpcCodec<T> codec, bool payloadNullable, IDisposable? physicalOwner)
    {
        ArgumentNullException.ThrowIfNull(codec);
        PooledAsyncStreamDispatcher<T>? dispatcher = null;
        lock (PoolGate)
        {
            if (s_poolHead is { } head)
            {
                s_poolHead = head._poolNext; head._poolNext = null; s_retainedCount--;
                dispatcher = head;
            }
        }
        dispatcher ??= new PooledAsyncStreamDispatcher<T>();

        dispatcher.Reset(enumerationToken, codec, payloadNullable);
        dispatcher._physicalOwner = physicalOwner;
        dispatcher.ActivateLease();
        return dispatcher;
    }

    private void ActivateLease()
    {
        while (true)
        {
            var state = Volatile.Read(ref _leaseState);
            if (GetLeaseStatus(state) != LeaseInactive)
                throw new InvalidOperationException("The stream dispatcher already has an active lease.");
            var activeState = unchecked(state + LeaseActive);
            if (Interlocked.CompareExchange(ref _leaseState, activeState, state) == state)
                return;
        }
    }

    private void Reset(
        CancellationToken enumerationToken,
        IRpcCodec<T> codec,
        bool payloadNullable)
    {
        _enumerationCancellationRegistration.Dispose();
        _enumerationCancellationRegistration = default;
        _additionalEnumerationCancellationRegistration.Dispose();
        _additionalEnumerationCancellationRegistration = default;

        _enumerationToken = enumerationToken;
        _additionalEnumerationToken = default;
        _codec = codec;
        _payloadNullable = payloadNullable;

        _waitSource = new ManualResetValueTaskSourceCore<bool>
        {
            RunContinuationsAsynchronously = true
        };

        _consumerSegment = _firstSegment;
        _producerSegment = _firstSegment;
        _consumerIndex = 0;
        _producerIndex = 0;
        _reservedItems = 0;
        _consumedItems = 0;

        Volatile.Write(ref _signalState, 0);
        Volatile.Write(ref _waiterState, 0);
        Volatile.Write(ref _completed, false);
        Volatile.Write(ref _disposed, false);

        // Do not reset _disposeFinalizedLeaseState here. A delayed caller that observed a
        // previous Disposing state must be able to recognize its old completed lease even after
        // this dispatcher has been returned and rented again. The next disposal overwrites it.

        Volatile.Write(ref _enumeratorTaken, 0);
        Volatile.Write(ref _dispatchState, null);

        _error = null;
        SetCurrent(default);
        PeerReadProgress = null;
        _bytesConsumed = null;
        _consumerAbandoned = null;
        _consumerAbandonedAsync = null;
        _flowControlRequestId = 0;
        _flowControlStreamId = 0;
        _consumerAbandonedRequestId = 0;
        _localAbortBytesConsumed = null;
        _localAbortRequestId = 0;
        _localAbortStreamId = 0;
        Volatile.Write(ref _localAbortRetentionLeaseState, 0);
        Volatile.Write(ref _localAbortDeliveryState, 0);
        Volatile.Write(ref _localAbortBufferRetired, 0);
        Volatile.Write(ref _consumerTerminal, 0);
        Volatile.Write(ref _terminalDispatchStateClosed, 0);
        Volatile.Write(ref _terminalWaiters, null);
        Volatile.Write(ref _testHooks, null);
        Volatile.Write(ref _terminalPublicationState, 0);
    }

    private bool TryAcquireDispatch(out long leaseState)
    {
        leaseState = Volatile.Read(ref _leaseState);
        return TryAcquireObservedDispatch(leaseState);
    }

    private bool TryAcquireObservedDispatch(long leaseState)
    {
        if (GetLeaseStatus(leaseState) != LeaseActive)
            return false;

        InvokeTestHook(4);
        Interlocked.Increment(ref _producerOperations);
        var currentLeaseState = Volatile.Read(ref _leaseState);
        if (IsSameLeaseGeneration(currentLeaseState, leaseState) &&
            GetLeaseStatus(currentLeaseState) is LeaseActive or LeaseDisposing)
        {
            return true;
        }

        if (Interlocked.Decrement(ref _producerOperations) < 0)
            throw new InvalidOperationException("Stream dispatcher producer lease underflowed.");
        TryReturnToPool();
        return false;
    }

    private void ReleaseDispatch(long leaseState)
    {
        var currentLeaseState = Volatile.Read(ref _leaseState);
        if (IsSameLeaseGeneration(currentLeaseState, leaseState))
        {
            if (Interlocked.Decrement(ref _producerOperations) < 0)
                throw new InvalidOperationException("Stream dispatcher producer lease underflowed.");
        }
        else
        {
            // Return temporarily advances the encoded generation before its final owner check.
            // An owner that acquired between the precheck and that CAS must still release once,
            // but a release from any fully rented later generation must remain a no-op.
            var transientReturnedState = unchecked(leaseState + 3);
            if (currentLeaseState != transientReturnedState || !TryReleaseTransientProducerOperation())
                return;
        }
        TryReturnToPool();
    }

    private bool TryReleaseTransientProducerOperation()
    {
        while (true)
        {
            var operations = Volatile.Read(ref _producerOperations);
            if (operations == 0)
                return false;
            if (Interlocked.CompareExchange(
                    ref _producerOperations,
                    operations - 1,
                    operations) == operations)
            {
                return true;
            }
        }
    }

    // A generated server-stream call can be handed to its consumer before an asynchronous
    // WaitForReady registration completes. Keep that unregistered lease out of the pool until
    // registration or failure has reached a terminal state.
    internal long RetainForRegistration()
    {
        if (!TryAcquireDispatch(out var leaseState))
            throw new ObjectDisposedException(
                typeof(PooledAsyncStreamDispatcher<T>).FullName,
                "The stream dispatcher was disposed before registration began.");
        return leaseState;
    }

    internal void ReleaseRegistrationRetention(long leaseState) => ReleaseDispatch(leaseState);

    // This is deliberately reachable only through the existing Runtime → UnitTests friend
    // boundary. It gates a rare second-dispose CAS so the old-generation/re-rent handoff can be
    // tested deterministically without reflection; it is never read by a first disposal.
    internal void SetBeforeConcurrentDisposeCompletionInstallForTests(Action? callback)
        => SetTestHook(0, callback);

    // Gates completion publication in CompleteCore's finally so a racing DisposeAsync can
    // install its completion while publication is still in flight (issue #206).
    internal void SetBeforeRemoteTerminalPublicationPublishForTests(Action? callback)
        => SetTestHook(1, callback);

    internal void SetBeforeRemoteTerminalPublicationCompletionInstallForTests(Action? callback)
        => SetTestHook(2, callback);

    internal void SetAfterRemoteTerminalPublicationCompletionInstallForTests(Action? callback)
        => SetTestHook(3, callback);

    internal void SetBeforeProducerOperationAcquireForTests(Action? callback)
        => SetTestHook(4, callback);

    internal void SetBeforeConsumerWaitOwnerAcquireForTests(Action? callback)
        => SetTestHook(5, callback);

    internal void SetAfterConsumerWaitResultForTests(Action? callback)
        => SetTestHook(6, callback);

    internal void SetBeforeReturnTransitionForTests(Action? callback)
        => SetTestHook(7, callback);

    internal void SetAfterReturnTransitionForTests(Action? callback)
        => SetTestHook(8, callback);

    internal void SetAfterDisposeFinalizedForTests(Action? callback)
        => SetTestHook(9, callback);

    internal void SetAfterCurrentReaderAcquireForTests(Action? callback)
        => SetTestHook(10, callback);

    private void SetTestHook(int index, Action? callback)
    {
        var hooks = Volatile.Read(ref _testHooks);
        if (hooks is null)
        {
            if (callback is null)
                return;
            var candidate = new Action?[11];
            hooks = Interlocked.CompareExchange(ref _testHooks, candidate, null) ?? candidate;
        }
        Volatile.Write(ref hooks[index], callback);
    }

    private void InvokeTestHook(int index)
    {
        var hooks = Volatile.Read(ref _testHooks);
        if (hooks is not null)
            Volatile.Read(ref hooks[index])?.Invoke();
    }

    private bool HasTestHooks()
    {
        var hooks = Volatile.Read(ref _testHooks);
        if (hooks is null)
            return false;
        foreach (var callback in hooks)
            if (callback is not null)
                return true;
        return false;
    }

    // --------------------------
    // Pooling (安全策略：必须 completed && empty 才回池)
    // --------------------------

    private void TryReturnToPool()
    {
        var disposingLeaseState = Volatile.Read(ref _leaseState);
        if (GetLeaseStatus(disposingLeaseState) != LeaseDisposing)
            return;
        TryReturnToPool(disposingLeaseState);
    }

    private void TryReturnToPool(long disposingLeaseState)
    {
        if (GetLeaseStatus(disposingLeaseState) != LeaseDisposing ||
            Volatile.Read(ref _leaseState) != disposingLeaseState)
            return;

        // 关键：不保证消费者 Dispose 后生产者停止 => 必须等 completed 才能安全回收
        if (!Volatile.Read(ref _completed) || !Volatile.Read(ref _disposed) ||
            Volatile.Read(ref _disposeFinalizedLeaseState) != disposingLeaseState || !IsEmpty() ||
            Volatile.Read(ref _producerOperations) != 0 || Volatile.Read(ref _consumerOperations) != 0 ||
            Volatile.Read(ref _waiterState) != 0 ||
            Volatile.Read(ref _dispatchState) is { } state &&
            (state.HasActiveDispatches || !state.IsDetached))
            return;

        var returnedState = unchecked(disposingLeaseState + 2);
        InvokeTestHook(7);
        if (Interlocked.CompareExchange(
                ref _leaseState,
                returnedState,
                disposingLeaseState) != disposingLeaseState)
            return;
        InvokeTestHook(8);

        // Close the acquire-vs-return race before clearing lease state.
        var dispatchState = Volatile.Read(ref _dispatchState);
        if (Volatile.Read(ref _producerOperations) != 0 || Volatile.Read(ref _consumerOperations) != 0 ||
            Volatile.Read(ref _waiterState) != 0 || !IsEmpty() ||
            dispatchState is { } && (dispatchState.HasActiveDispatches || !dispatchState.IsDetached))
        {
            if (Interlocked.CompareExchange(
                    ref _leaseState,
                    disposingLeaseState,
                    returnedState) != returnedState)
                throw new InvalidOperationException("The stream dispatcher return state changed unexpectedly.");
            // An owner can release while the state is temporarily Returned and miss its retry.
            // Re-check after restoring Disposing so the last release cannot strand this lease.
            TryReturnToPool(disposingLeaseState);
            return;
        }

        _enumerationCancellationRegistration.Dispose();
        _enumerationCancellationRegistration = default;
        _additionalEnumerationCancellationRegistration.Dispose();
        _additionalEnumerationCancellationRegistration = default;
        _enumerationToken = default;
        _additionalEnumerationToken = default;
        _error = null;
        _codec = null;
        _payloadNullable = false;
        PeerReadProgress = null;
        _bytesConsumed = null;
        _consumerAbandoned = null;
        _consumerAbandonedAsync = null;
        _flowControlRequestId = 0;
        _flowControlStreamId = 0;
        _consumerAbandonedRequestId = 0;
        _localAbortBytesConsumed = null;
        _localAbortRequestId = 0;
        _localAbortStreamId = 0;
        Volatile.Write(ref _localAbortRetentionLeaseState, 0);
        Volatile.Write(ref _localAbortDeliveryState, 0);
        Volatile.Write(ref _localAbortBufferRetired, 0);
        Volatile.Write(ref _dispatchState, null);
        // Another thread can return this rental as soon as FinalizeDispose
        // publishes its lease, before it reads the waiter. Complete that same
        // lease here too. Later installers observe the return and self-signal.
        var waiter = Volatile.Read(ref _disposeCompletion);
        if (waiter?.LeaseState == disposingLeaseState)
            waiter.Completion.TrySetResult();
        Volatile.Write(ref _disposeCompletion, null);
        Volatile.Write(ref _terminalWaiters, null);
        Volatile.Write(ref _testHooks, null);

        // 复位枚举器占用标记
        Volatile.Write(ref _enumeratorTaken, 0);
        SetCurrent(default);

        if (_totalCapacity > ShrinkThreshold)
        {
            // Return has exclusive ownership after the lease transition and final owner
            // check above. No active producer or returner can touch the free chain.
            while (_freeSegments is { } segment)
            {
                _freeSegments = segment.FreeNext;
                segment.FreeNext = null;
            }
            _firstSegment = new BufferSegment(InitialCapacity);
            _totalCapacity = InitialCapacity;
        }
        else
        {
            var active = _consumerSegment;
            if (RuntimeHelpers.IsReferenceOrContainsReferences<T>())
                Array.Clear(active.Items);
            Array.Clear(active.EncodedByteCounts);
            Volatile.Write(ref active.Published, 0);
            Volatile.Write(ref active.Next, null);
            for (var segment = _freeSegments; segment is not null; segment = segment.FreeNext)
            {
                if (RuntimeHelpers.IsReferenceOrContainsReferences<T>())
                    Array.Clear(segment.Items);
                Array.Clear(segment.EncodedByteCounts);
                Volatile.Write(ref segment.Published, 0);
                Volatile.Write(ref segment.Next, null);
            }
            _firstSegment = active;
        }
        _consumerSegment = _firstSegment;
        _producerSegment = _firstSegment;
        _consumerIndex = 0;
        _producerIndex = 0;

        Volatile.Write(ref _signalState, 0);
        Volatile.Write(ref _waiterState, 0);
        // ManualResetValueTaskSourceCore retains its last continuation/state after completion.
        // Replace it before this dispatcher becomes a static pool root so a completed consumer
        // state machine (and a collectible ALC captured by it) is not retained until the next Rent.
        _waitSource = new ManualResetValueTaskSourceCore<bool>
        {
            RunContinuationsAsynchronously = true
        };
        var owner = _physicalOwner;
        _physicalOwner = null;
        owner?.Dispose();
        // 注意：_completed/_disposed 会在下次 Reset 时统一清
        lock (PoolGate)
        {
            if (s_retainedCount < MaxRetainedDispatchers)
                (_poolNext, s_poolHead, s_retainedCount) = (s_poolHead, this, s_retainedCount + 1);
        }
    }

    internal static int RetainedCountForTests => Volatile.Read(ref s_retainedCount);

    internal int BufferCapacityForTests => _totalCapacity;

    internal bool HasRetainedReferencesForTests
    {
        get
        {
            if (PeerReadProgress is not null || _codec is not null || _physicalOwner is not null ||
                _error is not null || Volatile.Read(ref _dispatchState) is not null ||
                _bytesConsumed is not null || _localAbortBytesConsumed is not null ||
                _consumerAbandoned is not null || _consumerAbandonedAsync is not null ||
                _current is not null || _enumerationToken.CanBeCanceled ||
                _additionalEnumerationToken.CanBeCanceled ||
                !_enumerationCancellationRegistration.Equals(default) ||
                !_additionalEnumerationCancellationRegistration.Equals(default) ||
                Volatile.Read(ref _disposeCompletion) is not null ||
                Volatile.Read(ref _terminalWaiters) is not null ||
                HasTestHooks())
            {
                return true;
            }

            if (!RuntimeHelpers.IsReferenceOrContainsReferences<T>())
                return false;
            if (SegmentHasReferences(_firstSegment))
                return true;
            for (var segment = _freeSegments; segment is not null; segment = segment.FreeNext)
            {
                if (SegmentHasReferences(segment))
                    return true;
            }
            return false;
        }
    }

    private static bool SegmentHasReferences(BufferSegment segment)
    {
        for (var index = 0; index < segment.Items.Length; index++)
        {
            if (segment.Items[index] is not null)
                return true;
        }
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long GetLeaseStatus(long leaseState) => leaseState & LeaseStatusMask;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsSameLeaseGeneration(long first, long second)
        => (first & ~LeaseStatusMask) == (second & ~LeaseStatusMask);

    internal static void ClearPoolForTests()
    {
        lock (PoolGate)
        {
            while (s_poolHead is { } head)
                (s_poolHead, head._poolNext) = (head._poolNext, null);
            s_retainedCount = 0;
        }
    }
}
