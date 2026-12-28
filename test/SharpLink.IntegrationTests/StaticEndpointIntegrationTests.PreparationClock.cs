using Microsoft.Extensions.Logging;

namespace SharpLink.IntegrationTests;

public sealed partial class StaticEndpointIntegrationTests
{
    [Test]
    [Arguments(1)]
    [Arguments(2)]
    public async Task PrepareTimerFailureShouldReleaseOperationAndAllowStop(int failingTimer)
    {
        await using var server = await TcpServerScope.StartAsync();
        var clock = new FailingPreparationClock();
        var client = SharpLinkClientBuilder.Create().DisableRequestTimeout()
            .DisableImplicitContractBinding()
            .UseTcp("127.0.0.1", server.Port).UseTimeProvider(clock).Build();
        var timeout = TimeSpan.FromSeconds(3);
        try
        {
            await client.ConnectAsync();
            var proxy = client.CreateProxy<IConnectionBehaviorService>();
            clock.FailTimer(failingTimer);
            try
            {
                await proxy.PrepareAsync(timeout);
                throw new Exception("The injected timer failure was not observed.");
            }
            catch (InvalidOperationException error) when (error.Message == "Injected Prepare timer failure") { }
            Ensure(server.OpenBindings == 0 && ((SharpLinkClient)client).ContractPrepareWaitersForDiagnostics == 0,
                "a rejected timer cannot leave a grant or waiter");
            await proxy.PrepareAsync(timeout);
            Ensure(server.OpenBindings == 1 && await proxy.Service.PingAsync(10) == 11,
                "the same Session can prepare after either timer fails");
        }
        finally
        {
            await client.StopAsync().AsTask().WaitAsync(timeout);
        }
    }

    [Test]
    [Arguments(1, false)]
    [Arguments(2, false)]
    [Arguments(1, true)]
    [Arguments(2, true)]
    public async Task PrepareTimerDisposalShouldPreserveTheBindingOutcome(int failingTimer, bool reject)
    {
        await using var server = await TcpServerScope.StartAsync();
        var fault = new InvalidOperationException("Injected binding timer disposal failure");
        var clock = new FailingPreparationClock();
        using var diagnostics = new PreparationTimerLog(fault);
        var client = SharpLinkClientBuilder.Create().DisableRequestTimeout()
            .DisableImplicitContractBinding().UseLoggerFactory(diagnostics)
            .UseTcp("127.0.0.1", server.Port).UseTimeProvider(clock).Build();
        var timeout = TimeSpan.FromSeconds(3);
        try
        {
            await client.ConnectAsync();
            var implementation = (SharpLinkClient)client;
            var options = new RpcProxyOptions { BalancePreparedEndpoints = true, AutoPrepareNewConnections = true };
            var channel = client.CreateContractChannel(client.GetLocalContract<IConnectionBehaviorService>(), options);
            var site = (SharpLinkClient.PreparedContractSite)channel;
            var rejection = new SharpLinkException(SharpLinkErrorCode.FailedPrecondition, "rejected before publication");
            if (reject)
                site.BeforePublishingPreparationForTests = (_, _) => throw rejection;

            clock.FailTimer(failingTimer, fault);
            try
            {
                await channel.PrepareAsync(timeout);
                Ensure(!reject, "the injected rejection must reach the caller");
            }
            catch (SharpLinkException error) when (reject && ReferenceEquals(error, rejection)) { }
            Ensure(diagnostics.Reported == 1 && implementation.ContractPrepareWaitersForDiagnostics == 0,
                "the timer fault is reported once without leaking a waiter");
            Ensure((implementation.GetAutomaticSiteForTesting<IConnectionBehaviorService>() is not null) == !reject,
                "only successful preparation enables automatic binding");
            if (reject)
            {
                await WaitUntilAsync(() => server.OpenBindings == 0, timeout);
                site.BeforePublishingPreparationForTests = null;
                await channel.PrepareAsync(timeout);
            }
            var proxy = client.CreateProxy<IConnectionBehaviorService>(options);
            Ensure(server.OpenBindings == 1 && await proxy.Service.PingAsync(10) == 11,
                "the shared route remains usable after a timer disposal failure");
        }
        finally { await client.StopAsync().AsTask().WaitAsync(timeout); }
    }

    private sealed class PreparationTimerLog(Exception expected) : ILoggerFactory, ILogger
    {
        internal int Reported;
        public ILogger CreateLogger(string categoryName) => this;
        public void AddProvider(ILoggerProvider provider) { }
        public void Dispose() { }
        public bool IsEnabled(LogLevel logLevel) => true;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (ReferenceEquals(exception, expected))
            {
                Interlocked.Increment(ref Reported);
                throw new InvalidOperationException("Injected secondary logger failure");
            }
        }
    }

    private sealed class FailingPreparationClock : TimeProvider
    {
        private int _remaining;
        private int _failed;
        internal bool Failed => Volatile.Read(ref _failed) != 0;
        private Exception? _disposalFault;
        internal void FailTimer(int index, Exception? disposalFault = null)
        {
            _disposalFault = disposalFault;
            Volatile.Write(ref _remaining, index);
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime == RpcSession.ContractBindingTimeout && period == Timeout.InfiniteTimeSpan &&
                Interlocked.Decrement(ref _remaining) == 0)
            {
                Volatile.Write(ref _failed, 1);
                if (_disposalFault is { } fault)
                    return new FaultingTimer(base.CreateTimer(callback, state, dueTime, period), fault);
                throw new InvalidOperationException("Injected Prepare timer failure");
            }
            return base.CreateTimer(callback, state, dueTime, period);
        }

        private sealed class FaultingTimer(ITimer timer, Exception fault) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => timer.Change(dueTime, period);
            public ValueTask DisposeAsync() => timer.DisposeAsync();
            public void Dispose()
            {
                timer.Dispose();
                throw fault;
            }
        }
    }
}
