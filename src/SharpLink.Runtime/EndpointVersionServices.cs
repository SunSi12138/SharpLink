using Microsoft.Extensions.Logging;

namespace SharpLink.Runtime;

/// <summary>Lives across session refreshes but never spans two endpoints on a shared context.</summary>
internal sealed class EndpointVersionServices(TimeProvider timeProvider)
{
    private VersionApprovalScheduler? _versionApprovals;
    private readonly Lock _versionObservationGate = new();
    private VersionObservationQueue? _versionObservations;
    private bool _versionObservationsSealed;

    // An endpoint owns application work even when a physical Session is replaced.
    internal VersionApprovalScheduler VersionApprovals
        => LazyInitializer.EnsureInitialized(ref _versionApprovals, static () => new());

    internal VersionObservationQueue ConfigureVersionObserverCore(
        Func<VersionNotice, CancellationToken, ValueTask> callback, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(callback);
        lock (_versionObservationGate)
        {
            ObjectDisposedException.ThrowIf(_versionObservationsSealed, this);
            if (_versionObservations is not null)
                throw new InvalidOperationException("The endpoint already owns a version observer.");
            var queue = new VersionObservationQueue(callback, timeProvider, logger);
            Volatile.Write(ref _versionObservations, queue);
            return queue;
        }
    }

    internal void PublishVersionNotice(VersionNotice notice)
        => Volatile.Read(ref _versionObservations)?.TryPublish(notice);

    internal void SealVersionObservations()
    {
        lock (_versionObservationGate)
        {
            _versionObservationsSealed = true;
            var queue = _versionObservations;
            Volatile.Write(ref _versionObservations, null);
            queue?.Seal();
        }
    }
}
