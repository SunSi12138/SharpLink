namespace SharpLink.Client;

internal sealed partial class SharpLinkClient : ISharpLinkClientConnectionPoolSizingControl
{
    private ulong _connectionPoolSizingGeneration;
    private Task? _connectionPoolSizingReconcileTask;

    public SharpLinkConnectionPoolSizingSnapshot GetConnectionPoolSizingSnapshot()
    {
        lock (_stateGate)
        {
            if (_cluster is not null)
            {
                var options = _cluster.Options;
                return new SharpLinkConnectionPoolSizingSnapshot(
                    _connectionPoolSizingGeneration,
                    SharpLinkConnectionPoolSizingKind.EndpointCluster,
                    MinConnections: 0,
                    options.MaxConnections,
                    options.MaxConnectionsPerEndpoint);
            }

            return new SharpLinkConnectionPoolSizingSnapshot(
                _connectionPoolSizingGeneration,
                SharpLinkConnectionPoolSizingKind.FixedEndpoint,
                _connectionPoolOptions.MinConnections,
                _connectionPoolOptions.MaxConnections,
                MaxConnectionsPerEndpoint: 0);
        }
    }

    SharpLinkRuntimeConfigurationUpdateResult ISharpLinkClientConnectionPoolSizingControl.UpdateFixedConnectionPoolSizing(
        int minConnections,
        int maxConnections)
        => UpdateFixedConnectionPoolSizingCore(minConnections, maxConnections);

    SharpLinkRuntimeConfigurationUpdateResult ISharpLinkClientConnectionPoolSizingControl.UpdateClusterConnectionPoolSizing(
        int maxConnections,
        int maxConnectionsPerEndpoint)
        => UpdateClusterConnectionPoolSizingCore(maxConnections, maxConnectionsPerEndpoint);

    private SharpLinkRuntimeConfigurationUpdateResult UpdateFixedConnectionPoolSizingCore(
        int minConnections,
        int maxConnections)
    {
        SharpLinkConnectionPoolSizingExtensions.ValidateFixed(minConnections, maxConnections);
        lock (_stateGate)
        {
            var state = DialPhase;
            if (IsRuntimeConfigurationPublicationClosed(state))
                return LifecycleClosed($"Connection-pool sizing cannot be updated while the client is {state}.");
            if (_cluster is not null)
            {
                return ModeConflict(
                    "The active Client uses an endpoint cluster. Use UpdateClusterConnectionPoolSizing instead.");
            }
            if (_connectionPoolOptions.MinConnections == minConnections &&
                _connectionPoolOptions.MaxConnections == maxConnections)
            {
                return SharpLinkRuntimeConfigurationUpdateResult.Success();
            }

            AdvanceConnectionPoolSizingGenerationLocked();
            _connectionPoolOptions.PublishRuntimeSizing(minConnections, maxConnections);
        }

        if (ReadyConnectionCount < minConnections)
            EnsureReconnectLoop();
        ScheduleConnectionPoolSizingReconciliation();
        return SharpLinkRuntimeConfigurationUpdateResult.Success();
    }

    private SharpLinkRuntimeConfigurationUpdateResult UpdateClusterConnectionPoolSizingCore(
        int maxConnections,
        int maxConnectionsPerEndpoint)
    {
        SharpLinkConnectionPoolSizingExtensions.ValidateCluster(maxConnections, maxConnectionsPerEndpoint);
        lock (_stateGate)
        {
            var state = DialPhase;
            if (IsRuntimeConfigurationPublicationClosed(state))
                return LifecycleClosed($"Connection-pool sizing cannot be updated while the client is {state}.");
            if (_cluster is null)
            {
                return ModeConflict(
                    "The active Client uses a fixed endpoint pool. Use UpdateFixedConnectionPoolSizing instead.");
            }
            if (maxConnections < _maximumReadinessWaitThreshold)
            {
                throw new ArgumentException(
                    "The cluster MaxConnections cannot be smaller than its configured ready-endpoint target.",
                    nameof(maxConnections));
            }

            var options = _cluster.Options;
            if (options.MaxConnections == maxConnections &&
                options.MaxConnectionsPerEndpoint == maxConnectionsPerEndpoint)
            {
                return SharpLinkRuntimeConfigurationUpdateResult.Success();
            }

            AdvanceConnectionPoolSizingGenerationLocked();
            options.PublishRuntimeConnectionLimits(maxConnections, maxConnectionsPerEndpoint);
        }

        ScheduleConnectionPoolSizingReconciliation();
        return SharpLinkRuntimeConfigurationUpdateResult.Success();
    }

    private void AdvanceConnectionPoolSizingGenerationLocked()
    {
        if (_connectionPoolSizingGeneration == ulong.MaxValue)
            throw new InvalidOperationException("Connection-pool sizing generation is exhausted.");
        _connectionPoolSizingGeneration++;
    }

    private void ScheduleConnectionPoolSizingReconciliation()
    {
        lock (_stateGate)
        {
            if (Volatile.Read(ref _stopStarted) != 0 || _shutdownCts.IsCancellationRequested)
                return;
            if (_connectionPoolSizingReconcileTask is { IsCompleted: false })
                return;

            _connectionPoolSizingReconcileTask = ReconcileConnectionPoolSizingAsync();
            TrackFrameworkTask(
                _connectionPoolSizingReconcileTask,
                "ConnectionPoolSizingReconciliation");
        }
    }

    private async Task ReconcileConnectionPoolSizingAsync()
    {
        while (!_shutdownCts.IsCancellationRequested)
        {
            var needsMore = _cluster is null
                ? ReconcileFixedPoolSizing()
                : ReconcileClusterPoolSizing(_cluster);
            if (!needsMore)
                return;

            try
            {
                await Task.Delay(
                    TimeSpan.FromMilliseconds(25),
                    _runtimeContext.TimeProvider,
                    _shutdownCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_shutdownCts.IsCancellationRequested)
            {
                return;
            }
        }
    }

    private bool ReconcileFixedPoolSizing()
    {
        List<ClientConnection>? marked = null;
        lock (_poolGate)
        {
            if (_poolStopping)
                return false;

            // Planned sources stay physically Ready to finish admitted work. They are
            // outside selectable capacity and must not make their replacement look surplus.
            var ready = _connections
                .Where(static connection => connection.CanAcceptCalls)
                .OrderBy(static connection => connection.ActiveCallCount == 0 ? 0 : 1)
                .ThenBy(static connection => connection.ActiveCallCount)
                .ToArray();
            var surplus = ready.Length - _connectionPoolOptions.MaxConnections;
            for (var index = 0; surplus > 0 && index < ready.Length; index++)
            {
                // A selection may still be transferring its reservation into pending work.
                if (ready[index].CallAdmissionReservationCount != 0 || !ready[index].MarkDraining())
                    continue;
                (marked ??= []).Add(ready[index]);
                surplus--;
            }

            if (marked is not null)
                PublishReadySnapshotLocked();
        }

        if (marked is not null)
        {
            for (var index = 0; index < marked.Count; index++)
                RetireDrainingConnectionIfIdle(marked[index]);
        }

        if (ReadyConnectionCount < _connectionPoolOptions.MinConnections)
            EnsureReconnectLoop();

        return ReadyConnectionCount > _connectionPoolOptions.MaxConnections ||
               ReadyConnectionCount < _connectionPoolOptions.MinConnections ||
               _expansionTask is { IsCompleted: false } ||
               _connectTask is { IsCompleted: false };
    }

    private bool ReconcileClusterPoolSizing(IEndpointClusterRuntime cluster)
    {
        var options = cluster.Options;
        var ready = cluster.CaptureReadyConnections();
        if (ready.Length == 0)
            return cluster.HasInFlightConnections();

        var remaining = new List<ClientConnection>(ready);
        var groups = remaining
            .GroupBy(static connection => (connection.EndpointId, connection.EndpointGeneration))
            .ToArray();

        for (var groupIndex = 0; groupIndex < groups.Length; groupIndex++)
        {
            var group = groups[groupIndex]
                .Where(static connection => connection.CanAcceptCalls)
                .OrderBy(static connection => connection.ActiveCallCount == 0 ? 0 : 1)
                .ThenBy(static connection => connection.ActiveCallCount)
                .ToArray();
            var surplus = group.Length - options.MaxConnectionsPerEndpoint;
            for (var index = 0; surplus > 0 && index < group.Length; index++)
            {
                if (!cluster.TryBeginResizeRetirement(group[index]))
                    continue;
                remaining.Remove(group[index]);
                surplus--;
            }
        }

        var totalSurplus = remaining.Count - options.MaxConnections;
        if (totalSurplus > 0)
        {
            var endpointCounts = remaining
                .GroupBy(static connection => (connection.EndpointId, connection.EndpointGeneration))
                .ToDictionary(static group => group.Key, static group => group.Count());
            var readyEndpointCount = endpointCounts.Count;
            var candidates = remaining
                .OrderBy(static connection => connection.ActiveCallCount == 0 ? 0 : 1)
                .ThenBy(static connection => connection.ActiveCallCount)
                .ToArray();

            for (var index = 0; totalSurplus > 0 && index < candidates.Length; index++)
            {
                var candidate = candidates[index];
                var key = (candidate.EndpointId, candidate.EndpointGeneration);
                var count = endpointCounts[key];
                if (count == 1 && readyEndpointCount <= _maximumReadinessWaitThreshold)
                    continue;
                if (!cluster.TryBeginResizeRetirement(candidate))
                    continue;

                endpointCounts[key] = count - 1;
                if (count == 1)
                    readyEndpointCount--;
                remaining.Remove(candidate);
                totalSurplus--;
            }
        }

        var after = cluster.CaptureReadyConnections();
        var perEndpointExceeded = after
            .GroupBy(static connection => (connection.EndpointId, connection.EndpointGeneration))
            .Any(group => group.Count() > options.MaxConnectionsPerEndpoint);
        return after.Length > options.MaxConnections ||
               perEndpointExceeded ||
               cluster.HasInFlightConnections();
    }
}
