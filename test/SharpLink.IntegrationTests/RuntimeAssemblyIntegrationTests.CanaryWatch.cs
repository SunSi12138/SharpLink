namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    [Test, NotInParallel]
    [Arguments("tcp", true)]
    [Arguments("tcp", false)]
    [Arguments("shared-memory", false)]
    public Task WatchRechecksAThirdPublicationWhenTheOldInvalidationArrivesLast(
        string transport, bool withdrawPrimary)
        => WithNStudyCoordinationPeersAsync(transport, VersionCoordinationPolicy.Manual, twoPeers: false,
            async (fixture, _, ct) =>
            {
                var (server, contracts, primary, candidate, _, _, first, _, _) = fixture;
                var (client, session, peer, a, _, receiver, sibling) = first;
                var initial = session.CapturePreparedRoute(a.Contract);
                var operations = session.ContractBindOperationForDiagnostics;
                client.WatchCanary(a.Contract, new SharpLinkWeightedGenerationRouter(100));
                Ensure((await server.StageCanaryAsync(primary, candidate)).Succeeded, "first catalog update");
                await WaitForNStudyAsync(() => initial.Candidate is not null, ct);
                var second = initial.Candidate!;
                var retiring = withdrawPrimary ? initial : second;
                var survivor = withdrawPrimary ? second : initial;
                var loader = new SharedContractServiceLoadContext(contracts.ContractAssembly);
                var publishing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                try
                {
                    var third = loader.LoadFromAssemblyPath(candidate.Location);
                    var service = third.GetType("SharpLink.DynamicPlugin.DynamicPluginService", true)!;
                    // Take the real invalidation worker's place for one token. The
                    // registry can still retire the service and publish its catalog.
                    Ensure(peer.PreparedBindings.Seal(retiring.Target), "hold the route retirement notice");
                    server.ContractManifestPublishBarrierForTesting = () =>
                    {
                        publishing.TrySetResult();
                        return resume.Task;
                    };
                    var removed = await server.UnregisterAssemblyAsync(withdrawPrimary ? primary : candidate,
                        TimeSpan.FromSeconds(5), ct);
                    Ensure(removed.ReferencesReleased, "retired module is no longer owned by the listener");
                    await publishing.Task.WaitAsync(ct);
                    Ensure((await server.StageCanaryAsync(withdrawPrimary ? candidate : primary, third)).Succeeded,
                        "R3 published before the preceding invalidation");
                    var target = server.ReadVersionTarget(third, a.Contract);
                    var signal = initial.Generation.Watcher!.Signal;
                    var catalog = signal.Changed;
                    resume.TrySetResult();
                    await catalog.WaitAsync(ct);
                    Ensure(session.GetGenerationWatches() is null && initial.Candidate == second &&
                           session.ContractBindOperationForDiagnostics == operations + 1,
                        "even after the catalog wakeup this watch cannot yet prepare R3");

                    var invalidated = signal.Changed;
                    var tokens = new long[ContractBindingWire.BindingLimit];
                    var count = peer.PreparedBindings.TakeInvalidated(tokens);
                    Ensure(count == 1 && tokens[0] == retiring.Token, "only one stale token");
                    await peer.Session.SendBindingInvalidationsAsync(tokens.AsMemory(0, count), ct);
                    Ensure(peer.PreparedBindings.TakeInvalidated(tokens) == 0, "invalidation worker is finished");
                    await invalidated.WaitAsync(ct);
                    await WaitForNStudyAsync(() => survivor.Candidate?.Target == target, ct);
                    await InvokeValueTaskAsync(receiver.Service, contracts.ContractType, "NoReturnAsync", 17, ct);
                    Ensure(NStudyCount(service, "Notifications") == 17 &&
                           session.ContractBindOperationForDiagnostics == operations + 2 &&
                           ReferenceEquals(session.CapturePreparedRoute(a.Contract), survivor) &&
                           !retiring.IsOpenOn(session) && await sibling.TouchAsync(1, ct) == 101,
                        "one fresh R3 grant on the same session, with no further publication or local watch reset");
                }
                finally
                {
                    resume.TrySetResult();
                    server.ContractManifestPublishBarrierForTesting = null;
                    loader.Unload();
                }
            });
}
