namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    // Lazily allocated once, under the owning pool's gate. Each client has exactly one topology.
    private OrderedDictionary<ClientConnection, ProtocolV2SessionRefreshRequested>? _sessionRefreshDebt;
    private object? _sessionRefreshWorker;

    // Deterministic review-race hooks. They are null in production and stay off the ordinary RPC path.
    // Only one reference on a production client; hook slots are allocated on test use.
    private Delegate?[]? _clientTestHookSlots;

    internal Action? _afterSessionRefreshEligibilitySwapTestHook
    {
        get => ReadClientTestHook<Action>(0);
        set => WriteClientTestHook(0, value);
    }

    internal Action<ClientConnection>? _beforeSessionRefreshEligibilityCommitTestHook
    {
        get => ReadClientTestHook<Action<ClientConnection>>(1);
        set => WriteClientTestHook(1, value);
    }

    internal Action<ClientConnection>? _afterSessionRefreshCommitReservationTestHook
    {
        get => ReadClientTestHook<Action<ClientConnection>>(2);
        set => WriteClientTestHook(2, value);
    }

    internal Action<ClientConnection>? _beforeSessionRefreshCutLockTestHook
    {
        get => ReadClientTestHook<Action<ClientConnection>>(3);
        set => WriteClientTestHook(3, value);
    }

    internal Action<ClientConnection, ClientConnection>? _beforeSessionRefreshCutPublicationTestHook
    {
        get => ReadClientTestHook<Action<ClientConnection, ClientConnection>>(4);
        set => WriteClientTestHook(4, value);
    }

    internal Action<ClientConnection, ClientConnection>? _afterSessionRefreshCutPublicationTestHook
    {
        get => ReadClientTestHook<Action<ClientConnection, ClientConnection>>(5);
        set => WriteClientTestHook(5, value);
    }

    internal Action<ClientConnection>? _beforeFatalFailurePublicationTestHook
    {
        get => ReadClientTestHook<Action<ClientConnection>>(6);
        set => WriteClientTestHook(6, value);
    }

    internal Action<ClientConnection>? _afterFatalFailurePublicationTestHook
    {
        get => ReadClientTestHook<Action<ClientConnection>>(7);
        set => WriteClientTestHook(7, value);
    }

    internal Action? _beforeSessionRefreshWorkerReleaseTestHook
    {
        get => ReadClientTestHook<Action>(8);
        set => WriteClientTestHook(8, value);
    }

    internal Action<ClientConnection>? _callAdmissionReservedTestHook
    {
        get => ReadClientTestHook<Action<ClientConnection>>(9);
        set => WriteClientTestHook(9, value);
    }

    internal Action<Task>? _beforeInitialRefreshWaitTestHook
    {
        get => ReadClientTestHook<Action<Task>>(10);
        set => WriteClientTestHook(10, value);
    }

    private T? ReadClientTestHook<T>(int index) where T : Delegate
    {
        var slots = Volatile.Read(ref _clientTestHookSlots);
        return slots is null ? null : (T?)Volatile.Read(ref slots[index]);
    }

    private void WriteClientTestHook<T>(int index, T? callback) where T : Delegate
    {
        var slots = Volatile.Read(ref _clientTestHookSlots);
        if (slots is null)
        {
            if (callback is null)
                return;
            var allocated = new Delegate?[11];
            slots = Interlocked.CompareExchange(ref _clientTestHookSlots, allocated, null) ?? allocated;
        }
        Volatile.Write(ref slots[index], callback);
    }

    internal void NotifyCallAdmissionReservedForTest(ClientConnection connection)
        => _callAdmissionReservedTestHook?.Invoke(connection);

    internal void NotifyBeforeSessionRefreshEligibilityCommitForTest(ClientConnection connection)
        => _beforeSessionRefreshEligibilityCommitTestHook?.Invoke(connection);

    internal void NotifyAfterSessionRefreshCommitReservationForTest(ClientConnection connection)
        => _afterSessionRefreshCommitReservationTestHook?.Invoke(connection);

    internal void NotifyBeforeSessionRefreshCutLockForTest(ClientConnection connection)
        => _beforeSessionRefreshCutLockTestHook?.Invoke(connection);

    internal void NotifyBeforeSessionRefreshCutPublicationForTest(ClientConnection source, ClientConnection replacement)
        => _beforeSessionRefreshCutPublicationTestHook?.Invoke(source, replacement);

    internal void NotifyAfterSessionRefreshCutPublicationForTest(ClientConnection source, ClientConnection replacement)
        => _afterSessionRefreshCutPublicationTestHook?.Invoke(source, replacement);

    internal void NotifyBeforeFatalFailurePublicationForTest(ClientConnection connection)
        => _beforeFatalFailurePublicationTestHook?.Invoke(connection);

    internal void NotifyAfterFatalFailurePublicationForTest(ClientConnection connection)
        => _afterFatalFailurePublicationTestHook?.Invoke(connection);

    internal void TryAdvancePlannedSessionRefreshRetirement(ClientConnection connection)
    {
        if (!connection.HasPlannedSessionRefreshRetirement)
            return;
        if (_cluster is not null)
        {
            _cluster.TryAdvancePlannedSessionRefreshRetirement(connection);
            return;
        }
        FixedPool.TryAdvancePlannedSessionRefreshRetirement(connection);
    }

    private void HandleSessionRefreshRequest(
        RpcSession session,
        ProtocolV2SessionRefreshRequested request)
    {
        if (_cluster is not null)
            _cluster.RequestSessionRefresh(session, request);
        else if (transportFactory is not AnonymousPipeClientTransportFactory)
            FixedPool.RequestSessionRefresh(session, request);
    }

    private static void CompleteSessionRefreshDebtLocked(
        OrderedDictionary<ClientConnection, ProtocolV2SessionRefreshRequested> debt,
        ClientConnection source,
        ClientConnection replacement,
        ProtocolV2SessionRefreshRequested processedRequest)
    {
        if (!debt.Remove(source, out var current) || current == processedRequest)
            return;

        // The replacement handshake may predate a request received during this attempt.
        // Transfer that unfulfilled intent at the cut, before source cleanup can remove it.
        // A notification from the replacement's own server takes precedence across instances.
        if (debt.TryGetValue(replacement, out var replacementRequest) &&
            (replacementRequest.ServerInstanceId != current.ServerInstanceId ||
             replacementRequest.DesiredGeneration >= current.DesiredGeneration))
        {
            return;
        }
        debt[replacement] = current;
    }

    private bool CanPlanFixedRefreshLocked()
    {
        var retiring = 0;
        foreach (var connection in _connections)
        {
            if (connection.State == ClientConnectionState.Draining || connection.HasPlannedSessionRefreshRetirement)
                retiring++;
        }
        // Every cut needs a slot: even an idle source can admit work while the replacement
        // connects. Planned sources retain physical sessions until those admitted calls drain.
        return retiring < _connectionPoolOptions.MaxConnections;
    }
}
