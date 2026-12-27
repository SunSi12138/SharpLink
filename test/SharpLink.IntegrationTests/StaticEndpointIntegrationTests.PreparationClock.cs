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
        var client = SharpClientBuilder.Create().DisableRequestTimeout()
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

    private sealed class FailingPreparationClock : TimeProvider
    {
        private int _remaining;
        private int _failed;
        internal bool Failed => Volatile.Read(ref _failed) != 0;
        internal void FailTimer(int index) => Volatile.Write(ref _remaining, index);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime == RpcSession.ContractBindingTimeout && period == Timeout.InfiniteTimeSpan &&
                Interlocked.Decrement(ref _remaining) == 0)
            {
                Volatile.Write(ref _failed, 1);
                throw new InvalidOperationException("Injected Prepare timer failure");
            }
            return base.CreateTimer(callback, state, dueTime, period);
        }
    }
}
