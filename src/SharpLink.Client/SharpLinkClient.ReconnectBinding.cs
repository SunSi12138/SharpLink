namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    internal partial class PreparedContractSite
    {
        // This boundary owns preparation only. No user request, stream producer or
        // admission decision may be retried here. A shared Bind runs independently
        // of every waiter's cancellation, including the first call after reconnect.
        private async ValueTask<PreparedBindingSite> BindAcrossReconnectAsync(
            RpcDeadline deadline, CancellationToken cancellationToken)
        {
            var clock = _client._runtimeContext.TimeProvider;
            if (!deadline.HasValue)
                deadline = RpcDeadline.Create(RpcSession.ContractBindingTimeout, clock);

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (deadline.IsExpired(clock))
                    throw CreateDeadlineExceededException();
                EnsureLocalReady();
                // Capture before inspecting the physical gates. A planned refresh
                // can replace a connection without changing the readiness counts.
                var changed = Volatile.Read(ref _client._remoteContractChanged).Task;
                var publication = Volatile.Read(ref _client._readinessPublication);
                if (Volatile.Read(ref _client._stopStarted) != 0)
                    throw CreateConnectionClosedException("Client stopped during contract acquisition.");
                if (!Volatile.Read(ref _client._hasReachedReady) ||
                    publication.Phase is not (ClientDialPhase.Ready or ClientDialPhase.Reconnecting) ||
                    publication.Facts.ActiveEndpoints == 0)
                    throw PreparedBindingSite.Unavailable();

                if (ReadPreparedForCall() is { } current && current.HasLiveRoute())
                    return current;

                var peers = _client.CaptureReadyPreparationConnections();
                if (peers.Length > 0 && Array.TrueForAll(peers, static peer => peer.CanAcceptCalls))
                {
                    try
                    {
                        var ready = await BindOnceAsync(deadline, cancellationToken).ConfigureAwait(false);
                        if (ready.HasLiveRoute())
                            return ready;
                        throw PreparedBindingSite.Unavailable();
                    }
                    catch (Exception error) when (IsRetirementFailure(error, cancellationToken) &&
                        Array.Exists(peers, static peer => !peer.CanAcceptCalls))
                    {
                        // The connection disappeared during Bind. Re-sample, even
                        // when its replacement has already been published.
                        continue;
                    }
                }

                _client.ReserveContractPrepareWaiter();
                try
                {
                    if (!await SharpLinkTimer.WaitAsync(changed, deadline, clock, cancellationToken).ConfigureAwait(false))
                        throw CreateDeadlineExceededException();
                }
                finally { _client.ReturnContractPrepareWaiter(); }
            }
        }

        private static bool IsRetirementFailure(Exception error, CancellationToken token)
            => !token.IsCancellationRequested &&
               error is (OperationCanceledException or SharpLinkException
               { Code: SharpLinkErrorCode.ConnectionClosed or SharpLinkErrorCode.Unavailable });
    }
}
