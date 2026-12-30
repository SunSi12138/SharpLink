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
        // Stream retirement and sending a wire Cancel have separate ownership.
        // In particular a GoAway rejection never owes a Cancel.
        var shouldNotifyPeer = completion.RequestPublished && ShouldSendCancel(in completion);

        if (completion.Reason == PendingCallCompletionReason.ConsumerAbandoned)
        {
            // Only the reader reaches this path after draining its own buffer.
            // Decode failure owes the same wire Cancel but still owns unread credit.
            Session.StreamManager.Unregister(completion.RequestId, 0);
            completion.Dispatcher?.Complete(completion.Exception);
        }
        else if (PendingCallCompletion.RequiresStreamAbort(completion.Reason, completion.RequestPublished, completion.Kind))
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
                TrackCancellationCleanup(drain, in completion, shouldNotifyPeer);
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
            SendPendingCancel(in completion);
    }

    private void SendPendingCancel(in PendingCallCompletion completion)
    {
        if (completion.FailedInput.HasValue)
            TrackCancellationCleanup(default, in completion, notifyPeer: true);
        else
            TrySendCancel(completion.RequestId, GetCancelReason(completion.Reason));
    }

    private void TrackCancellationCleanup(ValueTask drain, in PendingCallCompletion completion, bool notifyPeer)
    {
        Interlocked.Increment(ref _auxiliaryActiveCallCount);
        // The task owns the release even if shutdown rejects its registration.
        _client.TrackFrameworkTask(
            FinishCancellationAfterDispatchesAsync(drain, completion.RequestId, completion.Reason,
                notifyPeer, completion.FailedInput, completion.FailedInput.HasValue ? completion.Exception : null),
            "CancellationDispatchCleanup");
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
        PendingCallCompletionReason reason,
        bool notifyPeer,
        ushort? failedInput,
        Exception? inputError)
    {
        try
        {
            await drain.ConfigureAwait(false);
            if (!notifyPeer)
                return;
            // Only a committed tail must precede Cancel. No other input can
            // win this request, and no unrelated control traffic is fenced.
            if (failedInput is { } streamId)
                await Session.FlushFailedInputAsync(requestId, streamId, inputError!).ConfigureAwait(false);
            TrySendCancel(requestId, GetCancelReason(reason));
        }
        catch (Exception exception)
        {
            if (reason == PendingCallCompletionReason.SendFailure)
                Session.NotifyDisconnected(exception);
            else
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
