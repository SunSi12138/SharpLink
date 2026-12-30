namespace SharpLink.Server;

internal enum StreamProgressClaim : byte
{
    Stale,
    Accepted,
    LeaseAcquired
}

internal sealed partial class ServerCallCancellationState
{
    internal StreamProgressClaim BeginStreamProgress(long requestId, long generation)
    {
        lock (_lifetimeGate)
        {
            if (_disposeRequested || RequestId != requestId || _leaseGeneration != generation)
                return StreamProgressClaim.Stale;

            // For ordinary progress the lifetime gate already pins this generation.
            // The final volatile Reason read is the same delivery boundary as in
            // TryClaimStreamProgress. No state is used after an accepted claim.
            if ((!Deadline.HasValue ||
                    (ReferenceEquals(_timeProvider, TimeProvider.System) && !Deadline.IsExpired(TimeProvider.System))) &&
                Reason == ServerCallCancellationReason.None)
            {
                return StreamProgressClaim.Accepted;
            }

            // Run custom clocks, terminal arbitration and callbacks outside the gate.
            // The caller owns one use through any deferred cancellation notification.
            _externalUsers++;
            return StreamProgressClaim.LeaseAcquired;
        }
    }
}
