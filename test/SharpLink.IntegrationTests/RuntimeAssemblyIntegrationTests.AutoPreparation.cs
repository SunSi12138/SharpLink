namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    [Test]
    [NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AutoPrepareShouldNotDisplaceANewerLocalRegistrationAfterRefresh(bool requireExplicitPreparation)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        using var original = PluginBundle.Load("auto-prepare-original");
        using var next = PluginBundle.Load("auto-prepare-next", loadService: false);
        using var resume = new ManualResetEventSlim();
        var clock = new PausingBindClock(resume);
        // Only the dynamically loaded contract should issue a Bind on the replacement
        // session. Unrelated static handshake overflow shares the operation counter.
        await using var harness = await DynamicHarness.CreateAsync(clientTimeProvider: clock,
            configureClient: static builder => builder.DisableImplicitContractBinding());
        await RegisterAllAsync(harness, original);
        var client = (SharpLinkClient)harness.Client;
        var manifest = GetDynamicModule(client, original.ContractAssembly).Manifest;
        var contract = manifest.Contracts.Single(c => c.ContractType == original.ContractType).ContractId;
        var options = new RpcProxyOptions
        {
            BalancePreparedEndpoints = true,
            AutoPrepareNewConnections = true,
            RequireExplicitPreparation = requireExplicitPreparation
        };
        var timeout = TimeSpan.FromSeconds(4);
        var channel = client.CreateContractChannel(client.GetLocalContract(original.ContractAssembly, contract), options);
        await channel.PrepareAsync(timeout, ct);
        var initial = NStudyClientSession(client);

        clock.Arm(client);
        try
        {
            (await harness.Server.TryPublishDesiredSessionAsync(new() { MaxFramePayloadBytes = 128 * 1024 },
                SharpLinkSessionRolloutMode.RollingRefresh, ct)).RequirePublished();
            await clock.Paused.Task.WaitAsync(ct);
            var fresh = NStudyClientSession(client);
            Ensure(!ReferenceEquals(initial, fresh), "the rolling refresh published a replacement Session");
            Ensure(fresh.ContractBindOperationForDiagnostics == 0,
                "the original automatic Prepare pauses before acquiring the replacement Session's binding control");
            EnsureReplacementReleased(await client.ReplaceAssemblyAsync(original.ContractAssembly,
                next.ContractAssembly, timeout, ct), "same-hash local replacement");
            var current = client.CreateContractChannel(client.GetLocalContract(next.ContractAssembly, contract), options);
            var method = GetDynamicModule(client, next.ContractAssembly).Manifest.Contracts
                .Single(c => c.ContractType == next.ContractType).Methods.Single(m => m.Name == "UnaryAsync").Invocation;
            var responseCodec = RpcGeneratedCodecResolver.GetProvider(
                current.RuntimeContext, next.ContractAssembly).GetCodec<int>();
            ValueTask<int> InvokeAsync() => current.InvokeUnaryAsync(method, 41, new NStudyManualIntRequestCodec(),
                responseCodec, null, ct);

            if (requireExplicitPreparation)
                await current.PrepareAsync(timeout, ct);
            else
                Ensure(await InvokeAsync() == 42, "the replacement can bind on demand while the old clock is paused");
            Ensure(client.ContractPrepareWaitersForDiagnostics == 1 && fresh.ContractBindOperationForDiagnostics == 1,
                "the new registration acquired the Bind slot while the old automatic Prepare is still paused");
            var route = fresh.CapturePreparedRoute(contract);
            resume.Set();
            await WaitForNStudyAsync(() => client.ContractPrepareWaitersForDiagnostics == 0, ct);
            Ensure(await InvokeAsync() == 42, "the current registration can still use its route after the old Prepare exits");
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
