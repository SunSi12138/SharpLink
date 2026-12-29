using System.Collections.Generic;

namespace SharpLink.Hosting;

internal sealed class SharpLinkServerHostedService(
    SharpLinkServerBuilder builder,
    ILoggerFactory loggerFactory,
    IServiceProvider serviceProvider,
    SharpLinkServerReadiness readiness,
    IHostApplicationLifetime applicationLifetime,
    AnonymousPipeAllocatorAccessor allocatorAccessor,
    HostedRuntime? runtime = null) : IHostedService, IAsyncDisposable, IDisposable
{
    private readonly Lock _stopGate = new();
    private ISharpLinkServer? _server;
    private Task? _terminalObserver;
    private Task? _stopTask;
    private int _stopRequested;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ISharpLinkServer server;
        lock (_stopGate)
        {
            if (Volatile.Read(ref _stopRequested) != 0 || _stopTask is not null)
                throw new InvalidOperationException("The SharpLink server host has already stopped.");
            if (_server is not null)
                throw new InvalidOperationException("The SharpLink server host has already started.");

            builder.UseLoggerFactoryIfUnset(loggerFactory);
            builder.UseServiceProviderIfUnset(serviceProvider);
            if (runtime is not null)
                builder.AttachHostedRuntime(runtime.Context);
            server = builder.BuildWithTransportCapture(allocatorAccessor.CaptureTransport);
            _server = server;
        }

        try
        {
            await server.StartAsync(cancellationToken).ConfigureAwait(false);
            lock (_stopGate)
            {
                if (_stopTask is not null)
                    throw new InvalidOperationException("The SharpLink server host stopped during startup.");
                readiness.Publish(server);
                Volatile.Write(ref _terminalObserver, ObserveTerminalAsync(server));
            }
        }
        catch (Exception startException)
        {
            var failures = new List<Exception> { startException };
            try { await BeginStop(TimeSpan.Zero).ConfigureAwait(false); }
            catch (Exception cleanupException) { AddFailure(ref failures, cleanupException); }
            if (failures is { Count: 1 })
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(startException).Throw();
            throw new AggregateException(failures ?? []);
        }
    }

    private async Task ObserveTerminalAsync(ISharpLinkServer server)
    {
        try
        {
            await server.WaitForShutdownAsync().ConfigureAwait(false);
            if (Volatile.Read(ref _stopRequested) == 0 &&
                !applicationLifetime.ApplicationStopping.IsCancellationRequested)
            {
                loggerFactory.CreateLogger<SharpLinkServerHostedService>().LogCritical(
                    "SharpLink server terminated unexpectedly.");
                applicationLifetime.StopApplication();
            }
        }
        catch (Exception exception)
        {
            if (Volatile.Read(ref _stopRequested) != 0 ||
                applicationLifetime.ApplicationStopping.IsCancellationRequested)
            {
                return;
            }
            loggerFactory.CreateLogger<SharpLinkServerHostedService>().LogCritical(
                exception,
                "SharpLink server terminated because of an unrecoverable runtime failure.");
            applicationLifetime.StopApplication();
        }
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        var stopTask = BeginStop(TimeSpan.FromSeconds(30));
        return cancellationToken.CanBeCanceled
            ? stopTask.WaitAsync(cancellationToken)
            : stopTask;
    }

    // The host may dispose services without calling StopAsync after a later startup
    // failure. This endpoint owns its cleanup even with a caller-provided context.
    public ValueTask DisposeAsync()
        => new(BeginStop(TimeSpan.Zero, disposing: true));

    // Server-only ServiceProviders also support synchronous disposal.
    public void Dispose()
        => Task.Run(() => DisposeAsync().AsTask()).GetAwaiter().GetResult();

    private Task BeginStop(TimeSpan grace, bool disposing = false)
    {
        lock (_stopGate)
        {
            if (_stopTask is not null)
            {
                // An explicit Stop already reported its own failure. A concurrent
                // Dispose still joins any outstanding cleanup.
                return disposing && _stopTask.IsCompleted ? Task.CompletedTask : _stopTask;
            }
            Volatile.Write(ref _stopRequested, 1);
            var owner = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
            _stopTask = owner.Task.Unwrap();
            owner.SetResult(StopCoreAsync(grace));
            return _stopTask;
        }
    }

    private async Task StopCoreAsync(TimeSpan grace)
    {
        var server = Interlocked.Exchange(ref _server, null);
        if (server is null)
        {
            builder.DisposeUnbuiltResources();
            return;
        }

        List<Exception>? failures = null;
        try
        {
            await server.StopAsync(grace).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            AddFailure(ref failures, exception);
        }

        try { readiness.Clear(server); }
        catch (Exception exception) { AddFailure(ref failures, exception); }

        var terminalObserver = Volatile.Read(ref _terminalObserver);
        if (terminalObserver is not null)
            await terminalObserver.ConfigureAwait(false);
        Volatile.Write(ref _terminalObserver, null);

        if (failures is { Count: 1 })
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failures[0]).Throw();
        if (failures is { Count: > 1 })
            throw new AggregateException(failures);
    }

    private static void AddFailure(ref List<Exception>? failures, Exception exception)
    {
        failures ??= [];
        for (var index = 0; index < failures.Count; index++)
        {
            if (ReferenceEquals(failures[index], exception))
                return;
        }
        failures.Add(exception);
    }
}
