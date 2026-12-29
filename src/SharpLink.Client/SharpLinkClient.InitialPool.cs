namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    private Task? PendingInitialBatch =>
        _connectionPoolOptions.MaxConcurrentInitialConnections > 1 && _connectTask is { IsCompleted: false } task
            ? task
            : null;

    private async Task ConnectInitialAsync(CancellationToken cancellationToken, CredentialAttempt? credential, Task? launch)
    {
        var connected = new List<ClientConnection>(_connectionPoolOptions.MinConnections);
        try
        {
            if (launch is not null)
                await launch.ConfigureAwait(false);
            if (_connectionPoolOptions.MaxConcurrentInitialConnections == 1)
            {
                for (var index = 0; index < _connectionPoolOptions.MinConnections; index++)
                    if (await ConnectOneAsync(cancellationToken, credential).ConfigureAwait(false) is { } connection)
                        connected.Add(connection);
            }
            else
            {
                await ConnectInitialBatchesAsync(connected, cancellationToken, credential).ConfigureAwait(false);
            }
            PublishReadyState();
        }
        catch (Exception connectException)
        {
            List<Exception>? cleanupExceptions = null;
            for (var index = 0; index < connected.Count; index++)
            {
                // A published member may already belong to graceful stop or
                // a detached retirement. Only its removal transfers disposal.
                if (!RemoveReadyConnection(connected[index], retainForStop: true))
                    continue;
                try
                {
                    await connected[index].DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception cleanupException)
                {
                    (cleanupExceptions ??= []).Add(cleanupException);
                }
            }
            if (!_shutdownCts.IsCancellationRequested)
                TransitionTo(ClientDialPhase.Faulted);
            if (cleanupExceptions is not null)
            {
                cleanupExceptions.Insert(0, connectException);
                throw new AggregateException(cleanupExceptions);
            }
            throw;
        }
    }

    private async Task ConnectInitialBatchesAsync(
        List<ClientConnection> connected,
        CancellationToken cancellationToken,
        CredentialAttempt? credential)
    {
        var batch = new (Task<ClientConnection?> Dial, CredentialAttempt? Origin)[
            Math.Min(_connectionPoolOptions.MaxConcurrentInitialConnections, _connectionPoolOptions.MinConnections)];
        var attempted = 0;
        while (true)
        {
            if (Volatile.Read(ref _stopStarted) != 0)
                throw CreateConnectionClosedException("Client stopped while connecting.");
            var count = Math.Min(batch.Length, _connectionPoolOptions.MinConnections - attempted);
            if (count <= 0)
                return;

            for (var index = 0; index < count; index++)
            {
                if (Volatile.Read(ref _stopStarted) != 0)
                {
                    count = index;
                    break;
                }
                var origin = BeginCredentialAttempt();
                batch[index] = (ConnectOneAsync(cancellationToken, origin, initialBatch: true), origin);
            }

            // Each successful dial already owns a published connection. Drain the entire batch so
            // rollback sees late successes and only the first failure in dial order selects a receipt.
            InitialDialResult first = default;
            for (var index = 0; index < count; index++)
            {
                try
                {
                    if (await batch[index].Dial.ConfigureAwait(false) is { } connection)
                        connected.Add(connection);
                }
                catch (Exception error)
                {
                    if (first.Failure is null)
                        first = new InitialDialResult(error, batch[index].Origin);
                }
            }
            attempted += count;
            if (first.Failure is not null)
            {
                credential?.Select(first.Origin);
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(first.Failure);
            }
        }
    }

    private async Task StartInitialSessionLoopAsync(
        Task<bool> published,
        ClientConnection connection,
        CancellationToken token,
        bool heartbeat)
    {
        // Registration and shutdown are serialized by the pool gate. The actual loop can
        // immediately observe a buffered GoAway and must start outside that gate.
        if (!await published.ConfigureAwait(false) || token.IsCancellationRequested)
            return;
        var loop = heartbeat
            ? RunHeartbeatSendLoopAsync(connection, token)
            : RunProcessRequestLoopAsync(connection, token);
        await loop.ConfigureAwait(false);
    }
}
