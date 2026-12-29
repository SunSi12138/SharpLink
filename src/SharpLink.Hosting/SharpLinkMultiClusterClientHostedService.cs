namespace SharpLink.Hosting;

internal sealed class SharpLinkMultiClusterClientHostedService(
    SharpLinkMultiClusterClientBuilder builder,
    SharpLinkMultiClusterClientAccessor accessor,
    ILoggerFactory loggerFactory) : IHostedService, IAsyncDisposable
{
    private readonly Lock _lifecycleGate = new();
    private ISharpLinkMultiClusterClient? _client;
    private Task? _stopTask;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            ISharpLinkMultiClusterClient client;
            lock (_lifecycleGate)
            {
                if (_stopTask is not null)
                    throw new InvalidOperationException("The SharpLink multi-cluster client host has already stopped.");
                if (_client is not null)
                    throw new DuplicateStartException();
                builder.UseLoggerFactoryIfUnset(loggerFactory);
                client = builder.Build();
                _client = client;
            }
            await client.StartAsync(cancellationToken).ConfigureAwait(false);
            accessor.SetClient(client);
        }
        catch (DuplicateStartException exception)
        {
            throw new InvalidOperationException(
                "The SharpLink multi-cluster client host has already started.",
                exception);
        }
        catch (Exception exception)
        {
            accessor.Fail(exception);
            try
            {
                await DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception cleanupException)
            {
                throw new AggregateException(exception, cleanupException);
            }
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(exception).Throw();
            throw new System.Diagnostics.UnreachableException();
        }
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        accessor.Stop();
        return HostedClientShutdown.Begin(_lifecycleGate, ref _stopTask, StopCoreAsync, cancellationToken);
    }

    private async Task StopCoreAsync()
    {
        var client = Interlocked.Exchange(ref _client, null);
        if (client is null)
            return;
        await HostedClientShutdown.StopAndDisposeAsync(client, static value => value.StopAsync()).ConfigureAwait(false);
    }

    public ValueTask DisposeAsync()
    {
        accessor.Stop();
        return new ValueTask(HostedClientShutdown.Begin(_lifecycleGate, ref _stopTask, DisposeCoreAsync));
    }

    private async Task DisposeCoreAsync()
    {
        var client = Interlocked.Exchange(ref _client, null);
        if (client is not null)
            await client.DisposeAsync().ConfigureAwait(false);
    }

    private sealed class DuplicateStartException : Exception;
}
