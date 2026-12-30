using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    [Test]
    [NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public Task SameGenerationReleaseDrainsOnlyWhenTheNewGrantCoversTheOldOne(bool narrower)
        => WithNStudyCoordinationPeersAsync("tcp", VersionCoordinationPolicy.Manual, twoPeers: false,
            async (fixture, _, ct) =>
            {
                var (server, contracts, _, _, before, _, first, _, _) = fixture;
                var (client, session, peer, a, _, receiver, _) = first;
                client.DisableRetry().RequirePublished();
                var holder = await HoldQueuedAdmissionAsync(server);
                var kernel = server.CurrentAdmissionProgramForTests!.Kernel;
                var queued = InvokeValueTaskAsync<int>(receiver.Service, contracts.ContractType,
                    "UnaryAsync", 41, ct).AsTask();
                try
                {
                    await WaitForNStudyAsync(() => kernel.QueuedCalls == 1, ct);
                    var method = GetDynamicModule(client, contracts.ContractAssembly).Manifest.Contracts
                        .Single(contract => contract.ContractId == a.Contract).Methods
                        .Single(item => item.Name == "UnaryAsync");
                    var bind = new ContractBind(a.Contract, a.Hash, a.Target);
                    if (narrower)
                        bind = bind with { Methods = [new(method.MethodId, method.SignatureHash)] };
                    var refreshed = await session.PrepareContractBindingAsync(bind, ct);
                    Ensure(refreshed.Status == ContractBindStatus.Bound && refreshed.Target == a.Target &&
                           refreshed.BindingId != a.BindingId, "same target with an independent grant");
                    await WaitForNStudyAsync(() => peer.PreparedBindings.Snapshot(a.Contract) == (1, 1, 1), ct);
                    holder.Lease!.Dispose();
                    if (narrower)
                        await EnsureQueuedSelectionUnavailableAsync(queued);
                    else
                        Ensure(await queued.WaitAsync(ct) == 42, "the original grant can finish after refresh");
                    await WaitForNStudyAsync(() => peer.PreparedBindings.Snapshot(a.Contract) == (1, 0, 0), ct);
                    Ensure(NStudyCount(before, "Created") == (narrower ? 0 : 1), "exact old admission outcome");
                }
                finally
                {
                    holder.Lease!.Dispose();
                    await ObserveQueuedTerminalAsync(queued);
                }
            });

    [Test]
    [NotInParallel]
    [Arguments("ordinary")]
    [Arguments("zero")]
    [Arguments("expire")]
    [Arguments("admit")]
    public Task CanaryDrainIsBoundedAndDoesNotGiveQueuedCallsAModuleLease(string path)
    {
        var clock = new ManualTimeProvider();
        return WithNStudyCoordinationPeersAsync("tcp", VersionCoordinationPolicy.Manual, twoPeers: false,
            async (fixture, _, ct) =>
            {
                var (server, contracts, primary, candidate, before, after, first, _, _) = fixture;
                var (client, _, peer, a, _, receiver, _) = first;
                client.DisableRetry().RequirePublished();
                var canary = path != "ordinary";
                if (canary)
                    Ensure((await server.StageCanaryAsync(primary, candidate)).Succeeded &&
                           await client.PrepareCanaryAsync(a.Contract, new SharpLinkWeightedGenerationRouter(0), ct),
                        "bind a live pair");

                var module = GetDynamicModule(server, primary);
                var holder = await HoldQueuedAdmissionAsync(server);
                var kernel = server.CurrentAdmissionProgramForTests!.Kernel;
                var queued = InvokeValueTaskAsync<int>(receiver.Service, contracts.ContractType,
                    "UnaryAsync", 41, ct).AsTask();
                try
                {
                    await WaitForNStudyAsync(() => kernel.QueuedCalls == 1, ct);
                    if (canary)
                    {
                        Ensure(await client.PromoteCanaryAsync(a.Contract, ct), "release the R1 route");
                        await WaitForNStudyAsync(() => !peer.PreparedBindings.HasOpenTarget(a.Target), ct);
                    }
                    var budget = path == "zero" ? TimeSpan.Zero : TimeSpan.FromSeconds(2);
                    var retirement = server.UnregisterAssemblyAsync(primary, budget, ct).AsTask();
                    Ensure(module.RemainingCalls == 0 && !queued.IsCompleted,
                        "admission waiters own no module execution leases");
                    if (path is "expire" or "admit")
                    {
                        clock.Advance(TimeSpan.FromSeconds(1));
                        Ensure(!retirement.IsCompleted && !module.ForcedCancellation.IsCancellationRequested,
                            "the canary drain waits even when there are no executing calls");
                        if (path == "expire")
                            clock.Advance(TimeSpan.FromSeconds(1));
                    }

                    if (path == "admit")
                    {
                        holder.Lease!.Dispose();
                        Ensure(await queued.WaitAsync(ct) == 42 && (await retirement.WaitAsync(ct)).ReferencesReleased &&
                               NStudyCount(before, "Created") == 1 && NStudyCount(after, "Created") == 0,
                            "the original waiter can finish inside the grace period");
                    }
                    else
                    {
                        Ensure((await retirement.WaitAsync(ct)).ReferencesReleased && kernel.QueuedCalls == 1,
                            "a revoked queued request does not retain an idle module");
                        holder.Lease!.Dispose();
                        await EnsureQueuedSelectionUnavailableAsync(queued);
                        Ensure(NStudyCount(before, "Created") == 0 && NStudyCount(after, "Created") == 0,
                            "a late grant neither revives the retired service nor moves to the candidate");
                    }
                    await WaitForNStudyAsync(() => kernel.QueuedCalls == 0 && kernel.ActivePermits == 0 &&
                        peer.PreparedBindings.Snapshot(a.Contract).Users == 0, ct);
                }
                finally
                {
                    holder.Lease!.Dispose();
                    await ObserveQueuedTerminalAsync(queued);
                }
            }, configureServer: builder => builder.UseTimeProvider(clock));
    }
}
