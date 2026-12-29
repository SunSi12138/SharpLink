namespace SharpLink.Runtime;

internal sealed partial class OutboundPendingTable
{
    private bool TryRent<T>(
        IRpcCodec<T> responseCodec,
        PendingCallKind kind,
        RpcDeadline deadline,
        CancellationToken cancellationToken,
        bool hasResponsePayload,
        bool responseNullable,
        IPendingCallCompletionObserver? completionObserver,
        out long id,
        out RpcRequestOperation<T> operation,
        ILogicalInvocationOwner? logicalOwner = null)
    {
        var published = false;
        RpcRequestOperation<T>? rented = null;
        try
        {
            rented = RpcOperationPool<T>.Rent();
            rented.SetLogicalOwner(logicalOwner);
            if (TryRegister(kind, rented, dispatcher: null, deadline, cancellationToken, out id,
                    responseCodec, completionObserver, hasResponsePayload, responseNullable, ref published))
            {
                operation = rented;
                return true;
            }
            operation = null!;
            return false;
        }
        finally
        {
            // Publication transfers logical completion to the same winner as the result.
            if (!published)
            {
                rented?.ReturnError();
                logicalOwner?.ReleaseDirectLogicalInvocation();
            }
        }
    }

    private bool TryRegister<T>(
        PendingCallKind kind,
        RpcRequestOperation<T> operation,
        IStreamDispatcher? dispatcher,
        RpcDeadline deadline,
        CancellationToken cancellationToken,
        out long id,
        IRpcCodec<T> responseCodec,
        IPendingCallCompletionObserver? completionObserver,
        bool hasResponsePayload,
        bool responseNullable,
        ref bool published)
    {
        if (!TryAcquireCapacity())
        {
            id = 0;
            return false;
        }

        try
        {
            var slots = Volatile.Read(ref _transitionSlots);
            if (slots is null)
            {
                if (Volatile.Read(ref _inlineSlot) is null)
                {
                    id = NextRequestId();
                    operation.Initialize(id, responseCodec, hasResponsePayload, responseNullable);
                    var call = PendingCall.Rent(this, id, kind, operation, dispatcher, deadline,
                        cancellationToken, completionObserver);
                    if (TryInstallInline(call, id))
                    {
                        published = true;
                        OnRegistered(call, id, deadline, cancellationToken);
                        return true;
                    }
                    call.ReturnUnused();
                }
                slots = PreparePages();
            }

            var installed = InstallPagedCall(slots, kind, operation, dispatcher, deadline, cancellationToken,
                responseCodec, hasResponsePayload, responseNullable, completionObserver, out id);
            published = true;
            OnRegistered(installed, id, deadline, cancellationToken);
            return true;
        }
        catch
        {
            if (!published)
                ReleaseCapacity();
            else
                _ = ConsumeFailedRegistrationAsync(operation);
            throw;
        }
    }

    // A published operation belongs to the terminal winner, even if a clock callback
    // completed it before registration threw. No caller will receive its single read.
    private static async Task ConsumeFailedRegistrationAsync<T>(RpcRequestOperation<T> operation)
    {
        try { _ = await operation.AsValueTask().ConfigureAwait(false); }
        catch { /* Preserve the registration failure. */ }
    }

    private bool TryRegister(
        PendingCallKind kind,
        IRpcOperation? operation,
        IStreamDispatcher? dispatcher,
        RpcDeadline deadline,
        CancellationToken cancellationToken,
        out long id,
        IPendingCallCompletionObserver? completionObserver = null)
    {
        if (!TryAcquireCapacity())
        {
            id = 0;
            return false;
        }

        var published = false;
        try
        {
            var slots = Volatile.Read(ref _transitionSlots);
            if (slots is null)
            {
                if (Volatile.Read(ref _inlineSlot) is null)
                {
                    id = NextRequestId();
                    var call = PendingCall.Rent(this, id, kind, operation, dispatcher, deadline,
                        cancellationToken, completionObserver);
                    if (TryInstallInline(call, id))
                    {
                        published = true;
                        OnRegistered(call, id, deadline, cancellationToken);
                        return true;
                    }
                    call.ReturnUnused();
                }
                slots = PreparePages();
            }

            var installed = InstallPagedCall(slots, kind, operation, dispatcher, deadline, cancellationToken,
                completionObserver, out id);
            published = true;
            OnRegistered(installed, id, deadline, cancellationToken);
            return true;
        }
        catch
        {
            if (!published)
                ReleaseCapacity();
            throw;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryAcquireCapacity()
    {
        var active = Interlocked.Increment(ref _activeSlots);
        if (active <= _capacity)
            return true;

        RefundRejectedCapacity();
        return false;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void RefundRejectedCapacity()
    {
        var remaining = Interlocked.Decrement(ref _activeSlots);
        if (remaining < 0)
            throw new InvalidOperationException("Pending request capacity accounting underflowed.");

        if (remaining < _capacity && Volatile.Read(ref _waiterCount) != 0)
            SignalSlotAvailable();

        if (remaining == 0)
            _owner.OnPendingCallCapacityIdle();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void OnRegistered(
        PendingCall call,
        long id,
        RpcDeadline deadline,
        CancellationToken cancellationToken)
    {
        _owner.OnPendingCallRegistered();
        call.MarkRegistered();
        // A MeterListener can synchronously cancel this request. It must never
        // wait for this thread to mark the call registered. From here on even
        // the listener may have returned 'call' to the pool and reused it.
        SharpLinkTelemetry.AddPendingRequests(1);
        try
        {
            if (deadline.HasValue)
                _deadlineScheduler.Observe(deadline);
            if (cancellationToken.IsCancellationRequested)
            {
                BeforePostRegistrationCancelForTests?.Invoke(id);
                TryComplete(id, PendingCallCompletionReason.UserCancellation);
            }
            // Disposal may have finished scanning before this slot was published.
            // Its terminal clock sample needs the same fallback as cancellation.
            if (Volatile.Read(ref _disposed) != 0)
                TryComplete(id, PendingCallCompletionReason.ConnectionClosed);
            else if (Volatile.Read(ref _goAway) is { } bound)
            {
                List<Exception>? failures = null;
                FailPendingSlot(ref ReadSlot(id), bound.Reason, ref failures, bound, id);
                ThrowTerminalCleanupFailures(failures);
            }
        }
        catch (Exception failure)
        {
            AbortRegistration(id, failure);
            throw;
        }

        // Until registration returns, the invoking code releases its own selection
        // reservation on failure. Transferring it earlier can consume a second caller's.
        _owner.OnPendingCallRegistrationSucceeded();
    }

    private void ReleaseSlot()
    {
        SharpLinkTelemetry.AddPendingRequests(-1);
        ReleaseCapacity();
    }

    private void ReleaseCapacity()
    {
        var remaining = Interlocked.Decrement(ref _activeSlots);
        if (remaining < 0)
            throw new InvalidOperationException("Pending request capacity accounting underflowed.");

        if (Volatile.Read(ref _waiterCount) != 0)
            SignalSlotAvailable();

        if (remaining == 0)
            _owner.OnPendingCallCapacityIdle();
    }

    private void SignalSlotAvailable()
    {
        if (Volatile.Read(ref _slotAvailableDisposed) != 0)
            return;

        try
        {
            _slotAvailable.Release();
        }
        catch (SemaphoreFullException)
        {
        }
        catch (ObjectDisposedException) when (Volatile.Read(ref _disposed) != 0)
        {
        }
    }

    private void DisposeSlotAvailable()
    {
        if (Interlocked.Exchange(ref _slotAvailableDisposed, 1) != 0)
            return;

        _slotAvailable.Dispose();
    }
}
