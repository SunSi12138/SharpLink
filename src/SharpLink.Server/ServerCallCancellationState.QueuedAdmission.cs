namespace SharpLink.Server;

internal readonly record struct QueuedRpcDispatchWork(
    ValueTask<AdmissionDecision> Admission,
    QueuedAdmissionPayload Payload,
    ServerConnectionState Connection,
    ProtocolV2FrameFlags Flags,
    StripedLongMap<ServerCallCancellationState> CancellationMap,
    CancellationToken ServerLoopToken,
    AdmissionProgram Program,
    PreparedMethodFacts Facts,
    CancellationToken ModuleCancellation);

internal sealed partial class ServerCallCancellationState
{
    // Keep the larger context lazy and bounded by the existing call-state pool.
    private QueuedRpcResume? _queuedRpcResume;

    // Only deferred concurrency waits need a slot. Keep the slot separate from
    // the call, so neither an unconsumed result nor a late cancellation can
    // retain a later request (or its server) through the cache.
    private DeferredWaitSlot? _waitSlot;

    internal DeferredWaitSlot GetDeferredWaitSlot()
        => Volatile.Read(ref _waitSlot) ?? InstallDeferredWaitSlot();

    private DeferredWaitSlot InstallDeferredWaitSlot()
    {
        var slot = new DeferredWaitSlot();
        return Interlocked.CompareExchange(ref _waitSlot, slot, null) ?? slot;
    }

    internal sealed class DeferredWaitSlot
    {
        internal IDeferredAdmissionCancellation? Spare;
    }

    // Reproduce a terminal winner paused just before its out-of-lock notification.
    internal IDeferredAdmissionCancellation TakeDeferredAdmissionCancellationForTests()
    {
        lock (_terminalGate)
        {
            var notification = _deferredAdmissionCancellation ??
                throw new InvalidOperationException("No deferred admission cancellation was attached.");
            _deferredAdmissionCancellation = null;
            return notification;
        }
    }

    internal void CancelFailedQueuedReservation(ServerCallCancellationReason reason)
    {
        try { TryCancel(reason); }
        catch (Exception failure) when (Deadline.HasValue)
        {
            // A failed deadline read must not leave a waiter armed on a failed
            // reservation. Keep the same terminal gate and any winner already selected.
            try { TryClaimTerminal(reason, signalCancellation: true, out _, out _, checkDeadline: false); }
            catch (Exception cleanup) { throw new AggregateException(failure, cleanup); }
            throw;
        }
    }

    internal void PrepareQueuedRpcDispatch(in QueuedRpcDispatchWork work)
    {
        (_queuedRpcResume ??= new QueuedRpcResume(this)).Prepare(in work);
        ArmDetachedResponse();
    }

    internal void ObserveQueuedRpcDispatch(
        SharpLinkServer server, ref ServerPreparedBindings.Use binding, ref IDisposable? requestScope)
    {
        TransferDetachedOwnership(server, ref binding, ref requestScope);
        _queuedRpcResume!.Observe();
    }

    private sealed class QueuedRpcResume(ServerCallCancellationState owner)
    {
        private QueuedRpcDispatchWork _work;
        private Action? _resume;

        internal void Prepare(in QueuedRpcDispatchWork work) => _work = work;

        internal void Observe()
        {
            var admission = _work.Admission;
            if (admission.IsCompleted)
            {
                Resume();
                return;
            }

            // Flow the request context, not its scheduler. A racing callback can
            // consume the source and return this state; don't touch it afterwards.
            admission.ConfigureAwait(false).GetAwaiter().OnCompleted(_resume ??= Resume);
        }

        private void Resume()
        {
            var work = _work;
            _work = default;
            // Give the completed source to its original consumer. This creates
            // an async frame only if the subsequent dispatch/response must wait.
            owner._detachedResponse = owner._detachedServer!.AwaitRpcAdmissionAsync(
                work.Admission, work.Payload, work.Connection, owner.RequestId, work.Flags,
                work.CancellationMap, work.ServerLoopToken, owner, work.Program, owner._detachedBinding,
                work.Facts, work.ModuleCancellation);
            owner.ObserveDetachedCompletion();
        }
    }
}
