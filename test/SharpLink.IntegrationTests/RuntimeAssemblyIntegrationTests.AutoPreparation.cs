namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    [Test]
    [NotInParallel]
    public async Task AutoPrepareShouldNotDisplaceANewerLocalRegistrationAfterRefresh()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        using var original = PluginBundle.Load("auto-prepare-original");
        using var next = PluginBundle.Load("auto-prepare-next", loadService: false);
        using var resume = new ManualResetEventSlim();
        var clock = new PausingBindClock(resume);
        await using var harness = await DynamicHarness.CreateAsync(clientTimeProvider: clock);
        await RegisterAllAsync(harness, original);
        var client = (SharpLinkClient)harness.Client;
        var manifest = GetDynamicModule(client, original.ContractAssembly).Manifest;
        var contract = manifest.Contracts.Single(c => c.ContractType == original.ContractType).ContractId;
        var options = new RpcProxyOptions { BalancePreparedEndpoints = true, AutoPrepareNewConnections = true };
        var timeout = TimeSpan.FromSeconds(4);
        var channel = client.CreateContractChannel(client.GetLocalContract(original.ContractAssembly, contract), options);
        await channel.PrepareAsync(timeout, ct);
        var initial = NStudyClientSession(client);

        clock.Arm(client);
        try
        {
            await harness.Server.PublishDesiredSessionAsync(new() { MaxFramePayloadBytes = 128 * 1024 },
                SharpLinkSessionRolloutMode.RollingRefresh, ct);
            await clock.Paused.Task.WaitAsync(ct);
            var fresh = NStudyClientSession(client);
            Ensure(!ReferenceEquals(initial, fresh) && fresh.ContractBindOperationForDiagnostics == 0,
                "the original automatic Prepare pauses before acquiring the replacement Session's binding control");
            EnsureReplacementReleased(await client.ReplaceAssemblyAsync(original.ContractAssembly,
                next.ContractAssembly, timeout, ct), "same-hash local replacement");
            var current = client.CreateContractChannel(client.GetLocalContract(next.ContractAssembly, contract), options);
            await current.PrepareAsync(timeout, ct);
            var route = fresh.CapturePreparedRoute(contract);
            resume.Set();
            await WaitForNStudyAsync(() => client.ContractPrepareWaitersForDiagnostics == 0, ct);
            Ensure(fresh.ContractBindOperationForDiagnostics == 1 && route.IsOpenOn(fresh) &&
                ReferenceEquals(route, fresh.CapturePreparedRoute(contract)),
                "a retired automatic Prepare cannot replace or release the current registration's published route");
        }
        finally { resume.Set(); }
    }

    private sealed class PausingBindClock(ManualResetEventSlim resume) : TimeProvider
    {
        private SharpLinkClient? _client;
        private int _timers;
        internal TaskCompletionSource Paused { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal void Arm(SharpLinkClient client) => Volatile.Write(ref _client, client);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            // The first timeout belongs to the shared Prepare. The second belongs
            // to the Session, just before the pending Bind is installed.
            if (dueTime == RpcSession.ContractBindingTimeout && period == Timeout.InfiniteTimeSpan &&
                Volatile.Read(ref _client) is { ContractPrepareWaitersForDiagnostics: > 0 } &&
                Interlocked.Increment(ref _timers) == 2)
            {
                Paused.TrySetResult();
                if (!resume.Wait(TimeSpan.FromSeconds(8)))
                    throw new TimeoutException("Timed out waiting to resume the old automatic Prepare.");
            }
            return base.CreateTimer(callback, state, dueTime, period);
        }
    }
}
