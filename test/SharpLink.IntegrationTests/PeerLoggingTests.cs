using Microsoft.Extensions.Logging;

namespace SharpLink.IntegrationTests;

public sealed class PeerLoggingTests
{
    [Test]
    public async Task ReverseOneWayFailureUsesDialerLoggerWithoutTakingOwnership()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        using var dialerLog = new DispatchLog();
        using var listenerLog = new DispatchLog();
        var ready = new TaskCompletionSource<IPeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var listener = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .UseLoggerFactory(listenerLog)
            .AddService<IConnectionBehaviorService>(new ConnectionBehaviorService())
            .OnPeerConnected(peer => { ready.TrySetResult(peer); });
        var port = ((IPEndPoint)listener.Transport!.LocalEndPoint!).Port;
        await using (var server = listener.Build())
        {
            await server.StartAsync(ct);
            await using var client = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port)
                .UseLoggerFactory(dialerLog).UseRequestTimeout()
                .AddService<IExceptionMappingBoundaryService>(new ExceptionMappingBoundaryService()).Build();
            await client.ConnectAsync(ct);
            var peer = await ready.Task.WaitAsync(ct);
            await peer.GetProxy<IExceptionMappingBoundaryService>().FailOneWayAsync();
            await dialerLog.Failure.Task.WaitAsync(ct);
        }
        if (listenerLog.Failure.Task.IsCompleted || listenerLog.Disposed || dialerLog.Disposed)
            throw new InvalidOperationException("Peer diagnostics crossed endpoints or disposed a caller-owned factory.");
    }

    private sealed class DispatchLog : ILoggerFactory, ILogger
    {
        internal readonly TaskCompletionSource Failure = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Disposed { get; private set; }

        public ILogger CreateLogger(string categoryName) => this;
        public void AddProvider(ILoggerProvider provider) { }
        public void Dispose() => Disposed = true;
        public bool IsEnabled(LogLevel logLevel) => true;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (eventId.Id == LogEvents.Rpc.OneWayDispatchFailed && logLevel == LogLevel.Warning && exception is not null)
                Failure.TrySetResult();
        }
    }
}
