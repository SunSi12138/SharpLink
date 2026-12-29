namespace SharpLink.Hosting;

internal sealed class SharpLinkClientHostedService(
    SharpLinkClientBuilder builder,
    SharpLinkClientAccessor accessor,
    ILoggerFactory loggerFactory,
    HostedRuntime? runtime = null) : IHostedService, IAsyncDisposable
{
    private readonly Lock _lifecycleGate = new();
    private ISharpLinkClient? _client;
    private Task? _stopTask;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            ISharpLinkClient client;
            lock (_lifecycleGate)
            {
                if (_stopTask is not null)
                    throw new InvalidOperationException("The SharpLink client host has already stopped.");
                if (_client is not null)
                    throw new DuplicateStartException();
                builder.UseLoggerFactoryIfUnset(loggerFactory);
                if (runtime is not null)
                    builder.AttachHostedRuntime(runtime.Context);
                client = builder.Build();
                _client = client;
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
        return BeginStop(cancellationToken, disposing: false);
    }

    private Task BeginStop(CancellationToken cancellationToken, bool disposing)
    {
        lock (_lifecycleGate)
        {
            if (_stopTask is not null)
                return _stopTask;
            var owner = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
            _stopTask = owner.Task.Unwrap();
            owner.SetResult(disposing ? DisposeCoreAsync() : StopCoreAsync(cancellationToken));
            return _stopTask;
        }
    }

    private async Task StopCoreAsync(CancellationToken cancellationToken)
    {
        var client = Interlocked.Exchange(ref _client, null);
        if (client is null)
        {
            builder.DisposeUnbuiltResources();
            return;
        }

        Exception? stopException = null;
        try
        {
            await client.StopAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            stopException = exception;
        }
        try
        {
            await client.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception cleanupException)
        {
            if (stopException is not null)
                throw new AggregateException(stopException, cleanupException);
            throw;
        }
        if (stopException is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(stopException).Throw();
    }

    public ValueTask DisposeAsync()
    {
        accessor.Stop();
        return new ValueTask(BeginStop(CancellationToken.None, disposing: true));
    }

    private async Task DisposeCoreAsync()
    {
        var client = Interlocked.Exchange(ref _client, null);
        if (client is not null)
            await client.DisposeAsync().ConfigureAwait(false);
        else
            builder.DisposeUnbuiltResources();
    }

    private sealed class DuplicateStartException : Exception;
}
