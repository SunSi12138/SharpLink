namespace SharpLink.Runtime;

// The existing supervised upload runner can be handed off after EOF. No extra
// work item or promise is needed for a successful upload with no callbacks.
internal interface IPeerInputProducerExit
{
    OutboundPendingTable Table { get; }
    void FinishAfterNotification();
}

// The slot and the writer each own one reference. A Peer producer also joins
// notification (including diagnostics) before releasing its writer reference.
internal sealed class PendingInputProducer : CancellationTokenSource
{
    private int _owners = 1;
    private bool _requestPublished;
    internal bool Started { get; set; }
    internal bool HasOneWaySiblings { get; set; }
    // Generated request writers assign one producer to each input direction 1..count.
    internal int PooledSizedCreditInputCount { get; set; }
    // Read under the live slot's completion gate or the writer's retained ownership.
    internal CancellationToken ProducerToken => base.Token;
    internal bool RequestPublished => Volatile.Read(ref _requestPublished);
    internal bool Peer { get; set; }
    private bool _notifying;
    private bool _notified;
    private object? _waitingWriter;

    // The first arrival leaves the runner and its original supervisor registration
    // here. Only the last arrival may return it to the pool.
    internal bool TryHandOff(IPeerInputProducerExit writer)
    {
        lock (this)
        {
            if (_notified)
                return false;
            if (!_notifying)
                writer.Table.PausePeerWriter();
            _waitingWriter = writer;
            return true;
        }
    }

    // OneWay has no runner. Its ordinary local EOF has already finished here.
    // Allocate a waiter only if another terminal won and is still notifying.
    internal Task? WaitForOneWayNotification()
    {
        if (!Peer || !Started)
            return null;
        lock (this)
        {
            if (_notified)
                return null;
            var waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waitingWriter = waiter;
            return waiter.Task;
        }
    }

    internal void MarkRequestPublished() => Volatile.Write(ref _requestPublished, true);

    internal void Retain() => Interlocked.Increment(ref _owners);

    internal void Release()
    {
        if (Interlocked.Decrement(ref _owners) == 0)
            base.Dispose();
    }

    internal void Terminate(PendingCallCompletionReason reason, IPendingCallOwner owner)
    {
        if (Peer && Started)
        {
            if (reason == PendingCallCompletionReason.LocalStreamComplete)
            {
                CompletePeerNotification();
                return;
            }

            lock (this)
            {
                _notifying = true;
                if (_waitingWriter is IPeerInputProducerExit writer)
                    writer.Table.ResumePeerWriter();
            }
            // A synchronous callback may need this same Peer reader for a reply.
            _ = CancelPeerProducerAsync(owner);
            return;
        }

        try
        {
            if (reason != PendingCallCompletionReason.LocalStreamComplete)
                base.Cancel();
        }
        catch (Exception failure) { ReportFailure(owner, failure); }
        finally { Release(); }
    }

    // The failing writer retains the producer until this task finishes. CancelAsync
    // sets the token before returning, without waiting on application callbacks that
    // may themselves depend on the server seeing the upload failure.
    internal async Task CancelFailedInputAsync(IPendingCallOwner owner)
    {
        try { await base.CancelAsync().ConfigureAwait(false); }
        catch (Exception failure) { ReportFailure(owner, failure); }
        finally { Release(); }
    }

    private async Task CancelPeerProducerAsync(IPendingCallOwner owner)
    {
        try
        {
            var callbacks = base.CancelAsync();
            if (!callbacks.IsCompletedSuccessfully)
                await callbacks.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        }
        catch (Exception failure) { ReportFailure(owner, failure); }
        finally { CompletePeerNotification(); }
    }

    private void CompletePeerNotification()
    {
        Release();
        object? waiting;
        lock (this)
        {
            _notified = true;
            waiting = _waitingWriter;
            _waitingWriter = null;
        }
        if (waiting is IPeerInputProducerExit writer)
            writer.FinishAfterNotification();
        else if (waiting is TaskCompletionSource waiter)
            waiter.TrySetResult();
    }

    private static void ReportFailure(IPendingCallOwner owner, Exception failure)
    {
        try { owner.OnProducerCancellationCallbackFailed(failure); }
        catch { /* Diagnostics cannot replace the pending call's terminal. */ }
    }
}

internal sealed partial class OutboundPendingTable
{
    private int _activeInputProducerCount;
    // Idle Peer writers stop counting as active after EOF, but retain their
    // bounded permit until the slot and any callbacks have also finished.
    private int _peerProducerReservations;
    internal int ActiveInputProducerCount => Volatile.Read(ref _activeInputProducerCount);
    internal void PausePeerWriter() => Interlocked.Decrement(ref _activeInputProducerCount);
    internal void ResumePeerWriter() => Interlocked.Increment(ref _activeInputProducerCount);

    internal PendingInputProducer? RetainInputProducer(long id)
    {
        ref var slot = ref ReadSlot(id);
        if (Volatile.Read(ref slot) is not { } call || call.Id != id)
            return null;
        lock (call.CompletionGate)
        {
            // A detached call can be reset and installed again without taking
            // this gate. Acquire its current slot before reading rental state.
            if (!ReferenceEquals(Volatile.Read(ref slot), call) || call.Id != id ||
                call.InputProducer is not { } admission || Volatile.Read(ref _disposed) != 0)
                return null;
            var peer = _owner.DeferProducerCancellationCallbacks;
            ref var budget = ref (peer ? ref _peerProducerReservations : ref _activeInputProducerCount);
            if (Interlocked.Increment(ref budget) > _capacity)
            {
                Interlocked.Decrement(ref budget);
                throw CreateResourceExhaustedException();
            }
            if (peer)
            {
                admission.Peer = true;
                Interlocked.Increment(ref _activeInputProducerCount);
            }
            admission.Retain();
            return admission;
        }
    }

    internal void ReleaseInputProducer(PendingInputProducer admission)
    {
        admission.Release();
        var remaining = Interlocked.Decrement(ref _activeInputProducerCount);
        if (admission.Peer)
            Interlocked.Decrement(ref _peerProducerReservations);
        if (remaining == 0)
            _owner.OnPendingCallCapacityIdle();
    }

    internal bool TryStartInputProducer(long id, PendingInputProducer admission, int pooledSizedCreditInputCount = 0)
    {
        ref var slot = ref ReadSlot(id);
        if (Volatile.Read(ref slot) is not { } call || call.Id != id)
            return false;
        lock (call.CompletionGate)
        {
            if (!ReferenceEquals(Volatile.Read(ref slot), call) || call.Id != id ||
                !call.RequestPublished || !ReferenceEquals(call.InputProducer, admission) ||
                admission.Started)
                return false;
            if (!TrySampleDeadline(ref slot, call, id, out var expired))
                return false;
            if (!expired)
            {
                admission.PooledSizedCreditInputCount = pooledSizedCreditInputCount;
                admission.Started = true;
                return true;
            }
        }
        TryComplete(id, PendingCallCompletionReason.DeadlineExceeded);
        return false;
    }
}
