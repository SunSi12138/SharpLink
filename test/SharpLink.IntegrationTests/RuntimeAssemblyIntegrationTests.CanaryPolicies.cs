using System.Reflection;

namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    [Test]
    [NotInParallel]
    [Arguments("tcp")]
    [Arguments("shared-memory")]
    public Task CanaryHealthUsesOnlyPublishedCandidateAttemptsAndRollsBackWithoutBinding(string transport)
        => WithNStudyCoordinationPeersAsync(transport, VersionCoordinationPolicy.Manual, twoPeers: false,
            async (fixture, _, ct) =>
            {
                var (server, contracts, primary, candidate, before, after, first, _, _) = fixture;
                var client = first.Client;
                var session = first.Session;
                var contract = contracts.ContractType;
                var included = CreatePreparedGeneratedProxy(client, contract,
                    new RpcProxyOptions { Metadata = Metadata("internal") });
                var excluded = CreatePreparedGeneratedProxy(client, contract,
                    new RpcProxyOptions { Metadata = Metadata("external") });
                await included.PrepareAsync(ct);
                await excluded.PrepareAsync(ct);
                var id = included.ContractId;
                var original = session.CapturePreparedRoute(id);
                var sticky = new SharpLinkStickyGenerationRouter("caller", requiredValue: "internal");
                var health = new SharpLinkHealthGenerationRouter(sticky, sampleSize: 2, failurePercent: 50);
                Ensure((await server.StageCanaryAsync(primary, candidate)).Succeeded &&
                       await client.PrepareCanaryAsync(id, health, ct), "candidate bound with local policy");
                var next = original.Candidate!;
                var binds = session.ContractBindOperationForDiagnostics;
                await InvokeValueTaskAsync(included.Service, contract, "NoReturnAsync", 1, ct);
                await InvokeValueTaskAsync(excluded.Service, contract, "NoReturnAsync", 1, ct);
                Ensure(NStudyCount(before, "Notifications") == 1 && NStudyCount(after, "Notifications") == 1,
                    "only the eligible caller entered R2");

                after.GetMethod("FailNextUnary")!.Invoke(null, null);
                try
                {
                    await InvokeValueTaskAsync<int>(included.Service, contract, "UnaryAsync", 42, ct);
                    throw new InvalidOperationException("The failing candidate attempt must reach the caller.");
                }
                catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.Internal) { }
                Ensure(health.IsRolledBack, "one candidate success and one candidate failure close the window");
                await InvokeValueTaskAsync(included.Service, contract, "NoReturnAsync", 1, ct);
                Ensure(NStudyCount(before, "Notifications") == 2 && NStudyCount(after, "Notifications") == 1 &&
                       ReferenceEquals(session, NStudyClientSession(client)) &&
                       session.ContractBindOperationForDiagnostics == binds && ReferenceEquals(original.Candidate, next),
                    "the very next eligible request reaches R1 without reconnecting or rebinding");

                health.Reset();
                await InvokeValueTaskAsync(included.Service, contract, "NoReturnAsync", 1, ct);
                Ensure(NStudyCount(after, "Notifications") == 2, "reset allows candidate traffic again");
                var latency = new SharpLinkHealthGenerationRouter(sticky, sampleSize: 1,
                    maxLatency: TimeSpan.FromMilliseconds(1));
                Ensure(await client.PrepareCanaryAsync(id, latency, ct), "replace the local policy in place");
                var held = InvokeValueTaskAsync<int>(included.Service, contract, "BlockAsync", ct).AsTask();
                try
                {
                    await ReadNStudyTask(after, "BlockStarted").WaitAsync(ct);
                    await Task.Delay(10, ct);
                    Ensure(!latency.IsRolledBack, "an incomplete request contributes no sample");
                }
                finally { after.GetMethod("ReleaseBlock")!.Invoke(null, null); }
                Ensure(await held.WaitAsync(ct) == 42 && latency.IsRolledBack,
                    "a slow response succeeds and trips the next local selection");
                Ensure(await client.PromoteCanaryAsync(id, ct) && next.Sampler is null &&
                       session.CapturePreparedBinding(id) == next.Token &&
                       session.ContractBindOperationForDiagnostics == binds,
                    "explicit promotion detaches the policy from the surviving route");
            });

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference> DiscardCollectibleCandidateAsync(SharpLinkServer server,
        SharpLinkClient client, Assembly contracts, Assembly primary, PreparedGeneratedProxy proxy,
        CancellationToken ct)
    {
        var loader = new SharedContractServiceLoadContext(contracts);
        var weak = new WeakReference(loader);
        try
        {
            var discarded = loader.LoadFromAssemblyPath(primary.Location);
            var policy = new SharpLinkHealthGenerationRouter(new SharpLinkWeightedGenerationRouter(100));
            Ensure((await server.StageCanaryAsync(primary, discarded)).Succeeded &&
                   await client.PrepareCanaryAsync(proxy.ContractId, policy, ct),
                "the promoted binding can be paired with another generation");
            var service = discarded.GetType("SharpLink.DynamicPlugin.DynamicPluginService", throwOnError: true)!;
            var contract = GetDynamicModule(client, contracts).Manifest.Contracts
                .Single(item => item.ContractId == proxy.ContractId).ContractType;
            await InvokeValueTaskAsync(proxy.Service, contract, "NoReturnAsync", 1, ct);
            Ensure(NStudyCount(service, "Notifications") == 1, "the discarded assembly served a monitored call");
            var candidate = NStudyClientSession(client).CapturePreparedRoute(proxy.ContractId).Candidate!;
            policy.RollbackToPrimary();
            Ensure(await client.DiscardCanaryAsync(proxy.ContractId, ct) && candidate.Sampler is null &&
                   (await server.UnregisterAssemblyAsync(discarded, TimeSpan.FromSeconds(5), ct)).ReferencesReleased,
                "an abandoned candidate is released without retiring the primary");
            return weak;
        }
        finally { loader.Unload(); }
    }

    private static async Task VerifyCanaryCollectionAsync(WeakReference context, CancellationToken ct)
    {
        for (var attempt = 0; context.IsAlive && attempt < 40; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            if (context.IsAlive)
                await Task.Delay(25, ct);
        }
        Ensure(!context.IsAlive, "the retired ALC is collectible while the other generation serves the same proxy");
    }
}
