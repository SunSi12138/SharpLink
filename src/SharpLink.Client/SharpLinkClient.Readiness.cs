namespace SharpLink.Client;

internal readonly record struct ClientReadinessFacts(
    int ActiveEndpoints,
    int ReadyEndpoints,
    int ReadyConnections,
    int TargetReadyEndpoints);

internal sealed class ClientReadinessPublication
{
    internal ClientReadinessPublication(ClientDialPhase phase, ClientReadinessFacts facts)
    {
        Phase = phase;
        Facts = facts;
        Changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    internal ClientDialPhase Phase { get; }

    internal ClientReadinessFacts Facts { get; }

    internal SharpLinkClientReadinessSnapshot Snapshot => new(
        SharpLinkClient.ToClusterState(Phase), Facts.ActiveEndpoints, Facts.ReadyEndpoints,
        Facts.ReadyConnections, Facts.TargetReadyEndpoints);

    internal TaskCompletionSource Changed { get; }
}

internal sealed partial class SharpLinkClient
{
    private readonly Lock _readinessGate = new();
    private readonly int _maximumReadinessWaitThreshold;
    private ClientReadinessFacts _readinessFacts;
    private ClientReadinessPublication _readinessPublication;
    private bool _hasReachedReady;

    public SharpLinkClientReadinessSnapshot GetReadinessSnapshot()
        => Volatile.Read(ref _readinessPublication).Snapshot;

    public ValueTask<SharpLinkClientReadinessSnapshot> WaitForReadinessAsync(
        int minimumReadyEndpoints,
        CancellationToken cancellationToken = default)
    {
        ValidateReadinessMinimum(minimumReadyEndpoints);
        cancellationToken.ThrowIfCancellationRequested();

        var publication = Volatile.Read(ref _readinessPublication);
        if (IsReadinessSatisfied(publication.Snapshot, minimumReadyEndpoints))
            return ValueTask.FromResult(publication.Snapshot);

        return WaitForReadinessCoreAsync(minimumReadyEndpoints, cancellationToken);
    }

    internal ClientReadinessPublication ReadinessPublicationForTesting
        => Volatile.Read(ref _readinessPublication);

    internal void CloseStopAdmissionForTesting()
        => Volatile.Write(ref _stopStarted, 1);

    internal Task ReadySignalForTesting
        => Volatile.Read(ref _readySignal).Task;

    internal void PublishReadinessFacts(ClientReadinessFacts facts)
    {
        ValidateReadinessFacts(facts);
        TaskCompletionSource? changed;
        lock (_readinessGate)
        {
            Volatile.Write(ref _readyConnectionVersion, _readyConnectionVersion + 1);
            _readinessFacts = facts;
            changed = PublishReadinessLocked();
            UpdateReadySignalLevelLocked();
        }
        changed?.TrySetResult();
        PulseSchemaCatalog();
        PulseRemoteContractWaiters();
    }

    private async ValueTask<SharpLinkClientReadinessSnapshot> WaitForReadinessCoreAsync(
        int minimumReadyEndpoints,
        CancellationToken cancellationToken)
    {
        try
        {
            await ConnectAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (
            !cancellationToken.IsCancellationRequested &&
            Volatile.Read(ref _stopStarted) != 0 &&
            exception is OperationCanceledException or SharpLinkException)
        {
            throw CreateConnectionClosedException(
                "Client stopped before the requested readiness level was observed.",
                exception);
        }

        return await WaitForPublishedReadinessAsync(minimumReadyEndpoints, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<SharpLinkClientReadinessSnapshot> WaitForPublishedReadinessAsync(
        int minimumReadyEndpoints, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var publication = Volatile.Read(ref _readinessPublication);
            var snapshot = publication.Snapshot;
            if (IsReadinessSatisfied(snapshot, minimumReadyEndpoints))
                return snapshot;

            ThrowIfReadinessWaitCannotContinue(publication.Phase);
            await publication.Changed.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private void ValidateReadinessMinimum(int minimumReadyEndpoints)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(minimumReadyEndpoints, 1);
        if (minimumReadyEndpoints > _maximumReadinessWaitThreshold)
        {
            throw new ArgumentOutOfRangeException(
                nameof(minimumReadyEndpoints),
                minimumReadyEndpoints,
                $"The configured topology supports readiness waits up to {_maximumReadinessWaitThreshold} endpoint(s).");
        }
    }

    private bool IsReadinessSatisfied(
        SharpLinkClientReadinessSnapshot snapshot,
        int minimumReadyEndpoints)
        => snapshot.ClusterState == SharpLinkClusterState.Ready &&
           snapshot.ReadyConnections > 0 &&
           snapshot.ReadyEndpoints >= minimumReadyEndpoints &&
           Volatile.Read(ref _stopStarted) == 0;

    private static void ThrowIfReadinessWaitCannotContinue(ClientDialPhase state)
    {
        if (state is ClientDialPhase.Draining or ClientDialPhase.Stopped)
            throw CreateConnectionClosedException("Client stopped before the requested readiness level was observed.");
        if (state == ClientDialPhase.Faulted)
        {
            throw new SharpLinkException(
                SharpLinkErrorCode.Unavailable,
                "The current Client readiness wait ended because the latest initial connection attempt faulted.");
        }
    }

    private TaskCompletionSource? PublishReadinessLocked()
    {
        var current = _readinessPublication;
        var phase = DialPhase;
        if (phase == current.Phase && _readinessFacts == current.Facts)
            return null;

        var next = new ClientReadinessPublication(phase, _readinessFacts);
        if (phase == ClientDialPhase.Ready && _readinessFacts.ReadyConnections > 0)
            Volatile.Write(ref _hasReachedReady, true);
        Volatile.Write(ref _readinessPublication, next);
        return current.Changed;
    }

    private void UpdateReadySignalLevelLocked()
    {
        var readyOrStopping = Volatile.Read(ref _stopStarted) != 0 ||
                              ((ClientDialPhase)Volatile.Read(ref _state) == ClientDialPhase.Ready &&
                               _readinessFacts.ReadyConnections != 0);
        lock (_readySignalGate)
        {
            if (readyOrStopping)
            {
                _readySignal.TrySetResult(true);
            }
            else if (_readySignal.Task.IsCompleted)
            {
                Volatile.Write(ref _readySignal, CreateReadySignal());
            }
        }
    }

    private static void ValidateReadinessFacts(ClientReadinessFacts facts)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(facts.ActiveEndpoints);
        ArgumentOutOfRangeException.ThrowIfNegative(facts.ReadyEndpoints);
        ArgumentOutOfRangeException.ThrowIfNegative(facts.ReadyConnections);
        ArgumentOutOfRangeException.ThrowIfNegative(facts.TargetReadyEndpoints);
        if (facts.ReadyEndpoints > facts.ActiveEndpoints)
            throw new ArgumentException("Ready endpoint count cannot exceed the active endpoint count.", nameof(facts));
        if (facts.TargetReadyEndpoints > facts.ActiveEndpoints)
            throw new ArgumentException("The current target cannot exceed the active endpoint count.", nameof(facts));
        if (facts.ReadyEndpoints == 0 && facts.ReadyConnections != 0)
            throw new ArgumentException("Ready connections require at least one ready endpoint.", nameof(facts));
        if (facts.ReadyConnections < facts.ReadyEndpoints)
            throw new ArgumentException("Every ready endpoint requires at least one ready connection.", nameof(facts));
    }
}
