namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    [Test]
    [NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public Task SchemaAndGeneratedGrantsRetireTogetherOnReplacement(bool coordinated)
        => WithNStudyCoordinationPeersAsync("tcp", VersionCoordinationPolicy.Manual, twoPeers: false,
            async (fixture, trace, ct) =>
            {
                var (server, contracts, oldAssembly, newAssembly, _, _, first, _, _) = fixture;
                var (client, session, peer, a, b, receiver, sibling) = first;
                var manifest = GetDynamicModule(client, contracts.ContractAssembly).Manifest;
                var descriptor = manifest.Contracts.Single(c => c.ContractId == a.Contract);
                var budget = TimeSpan.FromSeconds(5);
                var original = session.CapturePreparedRoute(a.Contract);
                var operations = session.ContractBindOperationForDiagnostics;
                IRpcContractChannel View() => client.CreateSchemaChannel(descriptor.ContractName, a.Contract,
                    a.Hash, descriptor.Methods);
                var view = View();
                var other = View();
                await Task.WhenAll(view.PrepareAsync(budget, ct).AsTask(), other.PrepareAsync(budget, ct).AsTask())
                    .WaitAsync(ct);
                var schema = session.CapturePreparedRoute(a.Contract, schema: true);
                Ensure(schema.Target == a.Target && schema.Token != original.Token &&
                       session.ContractBindOperationForDiagnostics == operations + 1 &&
                       peer.PreparedBindings.Snapshot(a.Contract) == (2, 0, 0),
                    "two schema views share one full grant independently of the generated module");
                trace.Record("BothGrantsOpen", a, schema.Acknowledgement);

                if (coordinated)
                {
                    var vote = new NStudyManualDecision();
                    var joining = client.NegotiateVersionReplacementAsync(WireVersionInitiator.Server, vote.DecideAsync, ct);
                    var replacing = server.StageVersionReplacementAsync(peer, oldAssembly, newAssembly, a.Contract,
                        WireVersionInitiator.Server, static (_, _) => ValueTask.FromResult(true), budget, ct);
                    await vote.Seen.WaitAsync(ct);
                    Ensure(schema.TryEnter(session), "hold a schema publisher at the append boundary");
                    try
                    {
                        vote.Approve();
                        await WaitForNStudyAsync(() => !original.IsOpenOn(session), ct);
                        // Taking the session gate observes the entire freeze, including the second route.
                        Ensure(session.FindSchemaRoute(a.Contract, a.Hash) is null && !schema.IsOpenOn(session) &&
                               !joining.IsCompleted && !replacing.IsCompleted &&
                               peer.PreparedBindings.TryResolve(schema.Token, out _),
                            "the vote freezes both routes and waits for the admitted schema publisher");
                    }
                    finally { schema.Leave(); }
                    Ensure(await joining.WaitAsync(ct) is not null, "the typed source resumes on the same session");
                    EnsureReplacementReleased((await replacing.WaitAsync(ct)).Replacement, "both sources drained");
                }
                else
                {
                    EnsureReplacementReleased(await server.ReplaceAssemblyAsync(oldAssembly, newAssembly, budget, ct),
                        "publish the new implementation without a version vote");
                    await WaitForNStudyAsync(() => !original.IsOpenOn(session) && !schema.IsOpenOn(session), ct);
                    await receiver.PrepareExact(new(a.Authority, a.Contract, a.Hash,
                        server.ReadVersionTarget(newAssembly, a.Contract)), budget, ct);
                }

                var typed = session.CapturePreparedRoute(a.Contract);
                Ensure(typed.Target != a.Target && session.FindSchemaRoute(a.Contract, a.Hash) is null &&
                       peer.PreparedBindings.Snapshot(a.Contract) == (1, 0, 0),
                    "only the replacement typed binding is open before schema rebind");
                await view.PrepareAsync(budget, ct);
                var fresh = session.CapturePreparedRoute(a.Contract, schema: true);
                Ensure(fresh.Target == typed.Target && fresh.Token != schema.Token &&
                       !await session.ReleasePreparedBindingAsync(a.Contract, ct, schema.Token, schema: true) &&
                       ReferenceEquals(fresh, session.FindSchemaRoute(a.Contract, a.Hash)) &&
                       ReferenceEquals(typed, session.CapturePreparedRoute(a.Contract)) &&
                       session.CapturePreparedBinding(b.Contract) == b.BindingId && await sibling.TouchAsync(1, ct) == 101 &&
                       peer.PreparedBindings.Snapshot(a.Contract) == (2, 0, 0),
                    "late rollback cannot remove either replacement grant or affect the sibling");
                await client.StopAsync(ct);
                Ensure(!fresh.IsOpenOn(session) && session.FindSchemaRoute(a.Contract, a.Hash) is null,
                    "closing the client detaches the final schema grant");
            });
}
