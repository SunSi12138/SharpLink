namespace SharpLink.Hosting;

internal sealed class SharpLinkClientHostedService(
    SharpLinkClientBuilder builder,
    SharpLinkClientAccessor accessor,
    ILoggerFactory loggerFactory,
    HostedRuntime? runtime = null) : IHostedService, IAsyncDisposable
{
    private readonly Lock _lifecycleGate = new();
    private ISharpLinkClient? _client;
    private Task? _buildCompleted;
    private Task? _stopTask;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            ISharpLinkClient client;
            TaskCompletionSource build;
            lock (_lifecycleGate)
            {
                if (_stopTask is not null)
                    throw new InvalidOperationException("The SharpLink client host has already stopped.");
                if (_client is not null || _buildCompleted is not null)
                    throw new DuplicateStartException();
                build = new(TaskCreationOptions.RunContinuationsAsynchronously);
                _buildCompleted = build.Task;
            }

            // Rollback can synchronously wait on a transport that calls StopAsync.
            // Publish the ownership decision before joining any shared cleanup.
            try
            {
                builder.UseLoggerFactoryIfUnset(loggerFactory);
                if (runtime is not null)
                    builder.AttachHostedRuntime(runtime.Context);
                client = builder.Build();
                _client = client;
            }
            finally { build.SetResult(); }

            lock (_lifecycleGate)
            {
                if (_stopTask is not null)
                    throw new InvalidOperationException("The SharpLink client host stopped during startup.");
            }
            await client.StartAsync(cancellationToken).ConfigureAwait(false);
            accessor.SetClient(client);
        }
        catch (DuplicateStartException exception)
        {
            throw new InvalidOperationException("The SharpLink client host has already started.", exception);
        }
        catch (Exception ex)
        {
            accessor.Fail(ex);
            try
            {
                await DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception cleanupException)
            {
                throw new AggregateException(ex, cleanupException);
            }
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex).Throw();
            throw new System.Diagnostics.UnreachableException();
        }
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        accessor.Stop();
        return HostedClientShutdown.Begin(_lifecycleGate, ref _stopTask, StopCoreAsync, cancellationToken);
    }

    private async ValueTask<ISharpLinkClient?> TakeClientAsync()
    {
        if (_buildCompleted is { } build)
            await build.ConfigureAwait(false);
        var client = Interlocked.Exchange(ref _client, null);
        if (client is null)
            builder.DisposeUnbuiltResources();
        return client;
    }

    private async Task StopCoreAsync()
    {
        var client = await TakeClientAsync().ConfigureAwait(false);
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
        var client = await TakeClientAsync().ConfigureAwait(false);
        if (client is not null)
            await client.DisposeAsync().ConfigureAwait(false);
    }

    private sealed class DuplicateStartException : Exception;
}
