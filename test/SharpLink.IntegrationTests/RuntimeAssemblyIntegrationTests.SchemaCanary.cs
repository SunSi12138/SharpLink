namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    [Test]
    [NotInParallel]
    [Arguments(true, true)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(false, false)]
    public Task IndependentSchemaViewsFollowSameHashCanaryDecision(bool promote, bool warm)
        => WithNStudyCoordinationPeersAsync("tcp", VersionCoordinationPolicy.Manual, twoPeers: false,
            async (fixture, trace, ct) =>
            {
                var (server, contracts, primary, candidate, before, after, first, _, _) = fixture;
                var (client, session, peer, a, b, receiver, sibling) = first;
                var descriptor = GetDynamicModule(client, contracts.ContractAssembly).Manifest.Contracts
                    .Single(c => c.ContractId == a.Contract);
                var budget = TimeSpan.FromSeconds(5);
                async Task<object> OpenViewAsync()
                {
                    var channel = client.CreateSchemaChannel(descriptor.ContractName, a.Contract,
                        a.Hash, descriptor.Methods);
                    await channel.PrepareAsync(budget, ct);
                    // Drive the independent schema channel with the real generated request and response codecs.
                    return descriptor.ProxyFactory(channel,
                        RpcGeneratedCodecResolver.GetProvider(channel.RuntimeContext, contracts.ContractType.Assembly));
                }

                var existing = warm ? await OpenViewAsync() : null;
                var schema = session.FindSchemaRoute(a.Contract, a.Hash);
                Ensure(warm ? schema is not null && schema.Target == a.Target && schema.Token != a.BindingId
                    : schema is null, "independent R1 schema grant only in the warm case");
                var blocked = InvokeValueTaskAsync<int>(existing ?? receiver.Service, contracts.ContractType,
                    "BlockAsync", ct).AsTask();
                try
                {
                    await ReadNStudyTask(before, "BlockStarted").WaitAsync(ct);
                    Ensure((await server.StageCanaryAsync(primary, candidate)).Succeeded, "same-hash R2 staged");
                    var target = server.ReadVersionTarget(candidate, a.Contract);
                    Ensure(await client.PrepareCanaryAsync(a.Contract, new SharpLinkWeightedGenerationRouter(), ct),
                        "R2 is bound alongside R1");
                    trace.Record("SchemaCanary", a, session.CapturePreparedRoute(a.Contract).Candidate!.Acknowledgement);
                    var cancelled = new CancellationToken(canceled: true);
                    try
                    {
                        await client.PromoteCanaryAsync(a.Contract, cancelled);
                        throw new InvalidOperationException("A pre-cancelled promotion must not commit.");
                    }
                    catch (OperationCanceledException error) when (error.CancellationToken == cancelled) { }
                    Ensure(session.CapturePreparedBinding(a.Contract) == a.BindingId &&
                           ReferenceEquals(session.FindSchemaRoute(a.Contract, a.Hash), schema),
                        "cancellation before the decision preserves both sources");
                    if (promote && schema is not null)
                    {
                        Ensure(schema.TryEnter(session), "hold an admitted schema append");
                        Task<bool> finishing;
                        try
                        {
                            finishing = client.PromoteCanaryAsync(a.Contract, ct).AsTask();
                            Ensure(!schema.IsOpenOn(session) && !finishing.IsCompleted &&
                                   peer.PreparedBindings.TryResolve(schema.Token, out _),
                                "promotion closes new R1 schema admissions but joins the admitted append before release");
                        }
                        finally { schema.Leave(); }
                        Ensure(await finishing.WaitAsync(ct), "promotion finishes after the last append");
                    }
                    else
                    {
                        Ensure(promote ? await client.PromoteCanaryAsync(a.Contract, ct)
                            : await client.DiscardCanaryAsync(a.Contract, ct), "canary decision completed");
                    }

                    if (existing is not null)
                        await InvokeValueTaskAsync(existing, contracts.ContractType, "NoReturnAsync", 1, ct);
                    var fresh = await OpenViewAsync();
                    foreach (var service in new[] { fresh, receiver.Service })
                        await InvokeValueTaskAsync(service, contracts.ContractType, "NoReturnAsync", 1, ct);
                    var calls = warm ? 3 : 2;
                    var current = session.CapturePreparedRoute(a.Contract, schema: true);
                    Ensure(current.Target == (promote ? target : a.Target) &&
                           current.Target == session.CapturePreparedRoute(a.Contract).Target &&
                           current.Token != session.CapturePreparedBinding(a.Contract) &&
                           (promote || !warm || ReferenceEquals(schema, current)) &&
                           NStudyCount(before, "Notifications") == (promote ? 0 : calls) &&
                           NStudyCount(after, "Notifications") == (promote ? calls : 0),
                        "new calls on both views and the typed proxy use the kept generation before server withdrawal");
                    Ensure(!blocked.IsCompleted, "the admitted R1 call remains active across the decision");
                }
                finally { before.GetMethod("ReleaseBlock")!.Invoke(null, null); }
                Ensure(await blocked.WaitAsync(ct) == 42 && session.CapturePreparedBinding(b.Contract) == b.BindingId &&
                       await sibling.TouchAsync(1, ct) == 101, "the old call finishes and its sibling is unchanged");
                await WaitForNStudyAsync(() => peer.PreparedBindings.Snapshot(a.Contract) == (2, 0, 0), ct);
            });
}
