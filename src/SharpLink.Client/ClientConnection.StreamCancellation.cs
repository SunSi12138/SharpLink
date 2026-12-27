namespace SharpLink.Client;

internal sealed partial class ClientConnection
{
    public ValueTask OnConsumerAbandonedAsync(
        long requestId,
        IStreamDispatchState? dispatchState)
    {
        if (PendingCalls.TryComplete(requestId, PendingCallCompletionReason.ConsumerAbandoned))
            return ValueTask.CompletedTask;

        if (dispatchState is null || !dispatchState.TryClaimLateAbandonment())
            return ValueTask.CompletedTask;

        Session.StreamManager.Unregister(requestId, 0);
        if (dispatchState.IsDetached)
        {
            if (Session.IsConnected)
                TrySendCancel(requestId, ProtocolV2CancelReason.ConsumerAbandoned);
            return ValueTask.CompletedTask;
        }

        if (!Session.IsConnected)
            return ValueTask.CompletedTask;

        return AwaitRemoteCompletionAndSendCancelAsync(requestId, dispatchState);
    }

    void IPendingCallOwner.OnResponseStreamCompleted(
        in PendingCallCompletion completion, long dispatcherGeneration, StreamLocalAbortResult abortResult)
    {
        var shouldSendCancel = ShouldSendCancel(in completion);
        // Local cleanup follows shouldSendCancel - a dispatcher must be torn down even when the
        // Request never reached the peer. Only the transport cancel is gated on publication: a
        // cancel for a Request the peer never received is discarded by it, and emitting one would
        // also let the cancel overtake a Request this connection is still serializing.
        var shouldNotifyPeer = shouldSendCancel && completion.RequestPublished;

        if (completion.Reason == PendingCallCompletionReason.ConsumerAbandoned)
        {
            // Only the reader reaches this path after draining its own buffer.
            // Decode failure owes the same wire Cancel but still owns unread credit.
            Session.StreamManager.Unregister(completion.RequestId, 0);
            completion.Dispatcher?.Complete(completion.Exception);
        }
        else if (shouldSendCancel)
        {
            var localAbort = completion.Dispatcher as IStreamLocalAbortDispatcher;
            ValueTask drain;
            bool completed;
            try
            {
                // Duplex already arbitrated the terminal before producer cancellation.
                var result = completion.Kind == PendingCallKind.DuplexStreaming
                    ? abortResult
                    : localAbort?.TryCompleteLocalAbort(dispatcherGeneration, completion.Exception)
                        ?? StreamLocalAbortResult.None;
                if (result == StreamLocalAbortResult.ConsumerOwnsCancellation)
                    return;
                drain = DrainCanceledStreamAsync(completion.RequestId, completion.Exception,
                    localAbort, dispatcherGeneration, result);
                // Keep synchronous cleanup failures on the original completion stack.
                completed = drain.IsCompleted;
                if (completed)
                    drain.GetAwaiter().GetResult();
            }
            catch (Exception exception)
            {
                FailStreamCleanup(exception);
                return;
            }
            if (!completed)
            {
                Interlocked.Increment(ref _auxiliaryActiveCallCount);
                try
                {
                    _client.TrackFrameworkTask(
                        FinishCancellationAfterDispatchesAsync(
                            drain,
                            completion.RequestId,
                            GetCancelReason(completion.Reason),
                            shouldNotifyPeer),
                        "CancellationDispatchCleanup");
                }
                catch
                {
                    ReleaseAuxiliaryActiveCall();
                    throw;
                }
                return;
            }
        }
        else
        {
            Session.StreamManager.CompleteStream(
                completion.RequestId,
                0,
                completion.Exception);
        }

        if (shouldNotifyPeer)
            TrySendCancel(completion.RequestId, GetCancelReason(completion.Reason));
    }

    private async ValueTask DrainCanceledStreamAsync(
        long requestId, Exception? exception, IStreamLocalAbortDispatcher? dispatcher,
        long generation, StreamLocalAbortResult result)
    {
        try
        {
            await Session.StreamManager.CompleteStreamAfterDispatchesAsync(
                requestId, 0, exception, preserveCredit: result == StreamLocalAbortResult.ExistingTerminal)
                .ConfigureAwait(false);
        }
        finally
        {
            if (result == StreamLocalAbortResult.Claimed)
                await dispatcher!.RetireLocalAbortBufferAsync(generation).ConfigureAwait(false);
        }
        if (result == StreamLocalAbortResult.ExistingTerminal)
            await dispatcher!.JoinDisposalAsync(generation).ConfigureAwait(false);
    }

    private async Task FinishCancellationAfterDispatchesAsync(
        ValueTask drain,
        long requestId,
        ProtocolV2CancelReason reason,
        bool notifyPeer)
    {
        try
        {
            await drain.ConfigureAwait(false);
            if (notifyPeer)
                TrySendCancel(requestId, reason);
        }
        catch (Exception exception)
        {
            FailStreamCleanup(exception);
        }
        finally
        {
            ReleaseAuxiliaryActiveCall();
        }
    }

    private async ValueTask AwaitRemoteCompletionAndSendCancelAsync(
        long requestId,
        IStreamDispatchState dispatchState)
    {
        try
        {
            await dispatchState.WaitForDetachedAsync(Session.LifetimeToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!Session.IsConnected)
        {
            return;
        }

        if (Session.IsConnected)
            TrySendCancel(requestId, ProtocolV2CancelReason.ConsumerAbandoned);
    }
}
