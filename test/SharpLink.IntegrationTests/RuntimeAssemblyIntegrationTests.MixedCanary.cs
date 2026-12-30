namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    [Test, NotInParallel]
    [Arguments("tcp", true, true)]
    [Arguments("tcp", false, false)]
    [Arguments("shared-memory", true, false)]
    [Arguments("shared-memory", false, true)]
    public Task MixedPromotionRetargetsOnlyToTheIndependentFullSchemaGrant(
        string transport, bool preparedBeforePair, bool subset)
    {
        var probe = new NStudyOutboundProbe();
        var sender = new NStudyHeldCompression();
        var decoder = new NStudyCountingCompression();
        return WithNStudyCoordinationPeersAsync(transport, VersionCoordinationPolicy.Manual, twoPeers: false,
            async (fixture, _, ct) =>
            {
                var (server, contracts, primary, candidate, before, after, first, _, _) = fixture;
                var (client, session, peer, a, _, _, _) = first;
                client.DisableRetry().RequirePublished();
                var descriptor = GetDynamicModule(client, contracts.ContractAssembly).Manifest.Contracts
                    .Single(c => c.ContractId == a.Contract);
                var schema = client.CreateSchemaChannel(descriptor.ContractName, a.Contract, a.Hash, descriptor.Methods);
                var method = descriptor.Methods.Single(m => m.Name == "UnaryAsync");
                var notice = descriptor.Methods.Single(m => m.Name == "NotifyAsync");
                var api = descriptor.ProxyFactory(schema,
                    RpcGeneratedCodecResolver.GetProvider(schema.RuntimeContext, contracts.ContractType.Assembly));
                var budget = TimeSpan.FromSeconds(5);
                if (preparedBeforePair)
                    await schema.PrepareAsync(budget, ct);

                Ensure((await server.StageCanaryAsync(primary, candidate)).Succeeded, "stage R2");
                var router = new SharpLinkWeightedGenerationRouter(0);
                var old = session.CapturePreparedRoute(a.Contract);
                if (subset)
                {
                    // Limit the real generated candidate Bind to a different method.
                    var observation = new ObservedVersionTarget(a.Authority, a.Contract, a.Hash,
                        server.ReadVersionTarget(candidate, a.Contract));
                    Ensure(await session.PrepareCanaryAsync(observation, router, ct, old,
                        [new HandshakeMethod(method.MethodId, method.SignatureHash)]), "typed subset accepted");
                    Ensure(old.Candidate!.Acknowledgement.Routes!.Single().MethodId == method.MethodId,
                        "the retained typed grant cannot send NotifyAsync");
                }
                else
                    Ensure(await client.PrepareCanaryAsync(a.Contract, router, ct), "prepare the whole typed grant");

                if (!preparedBeforePair)
                    await schema.PrepareAsync(budget, ct);
                var original = session.CapturePreparedRoute(a.Contract, schema: true);
                var next = old.Candidate!;
                var prepared = original.Candidate;
                var operations = session.ContractBindOperationForDiagnostics;
                Ensure((prepared is not null) == preparedBeforePair && original.Token != old.Token,
                    "only a view present during preparation already has an independent R2 grant");
                var small = subset;
                probe.StartRecording();
                var call = Task.Run(async () =>
                {
                    if (small)
                    {
                        await InvokeValueTaskAsync(api, contracts.ContractType, "NotifyAsync", 13, ct);
                        return;
                    }
                    var type = contracts.GetContractType("SharpLink.DynamicPlugin.DynamicPayload");
                    var payload = Activator.CreateInstance(type)!;
                    type.GetProperty("Label")!.SetValue(payload, new string('x', 4096));
                    type.GetProperty("Parent")!.SetValue(payload, payload);
                    Ensure(await InvokeValueTaskAsync<int>(api, contracts.ContractType, "UsePayloadAsync", payload, ct) == 4096,
                        "preserve compressed body");
                }, ct);
                PreparedContractRoute kept;
                try
                {
                    await sender.Entered.Task.WaitAsync(ct);
                    Ensure(await client.PromoteCanaryAsync(a.Contract, ct), "promotion while compression is blocked");
                    kept = session.CapturePreparedRoute(a.Contract, schema: true);
                    Ensure((prepared is null || ReferenceEquals(prepared, kept)) && kept.Token != next.Token &&
                           kept.Target == next.Target && kept.GetRouteId(notice.MethodId).IsValid &&
                           !original.IsOpenOn(session) && !call.IsCompleted && decoder.Decoded == 0 &&
                           session.ContractBindOperationForDiagnostics == operations + (preparedBeforePair ? 0UL : 1UL),
                        "an independent verified full successor is ready before the old append gate closes");
                    await WaitForNStudyAsync(() => peer.PreparedBindings.Snapshot(a.Contract) == (2, 0, 0), ct);
                }
                finally { sender.Release(); }

                await call.WaitAsync(ct);
                await WaitForNStudyAsync(() => NStudyCount(after, "Created") == 1 &&
                    NStudyCount(after, "Notifications") == (small ? 13 : 0) &&
                    probe.Flushed.Any(frame => ContractBindingWire.IsRequestFrame(frame.Header.Type)), ct);
                var head = probe.Flushed.Single(frame => ContractBindingWire.IsRequestFrame(frame.Header.Type));
                Ensure(head.BelongsTo(kept.Acknowledgement.Routes) && !head.BelongsTo(next.Acknowledgement.Routes) &&
                       sender.Compressed == 1 && decoder.Decoded == (small ? 0 : 1) && NStudyCount(before, "Created") == 0,
                    "one compressor pass and one submission on the complete schema grant only");
            }, factory => new NStudyFenceTransportFactory(factory, probe),
            configureClient: builder => builder
                .UseRuntime(options => options.Compression.Providers.Add(sender))
                .UseRequestCompressionPolicy(new SharpLinkCompressionSendPolicy
                {
                    MinimumPayloadBytes = subset ? 1 : 256,
                    MinimumSavingsBytes = 8,
                    MinimumSavingsRatio = 0.05
                }),
            configureServer: builder => builder.UseRuntime(options => options.Compression.Providers.Add(decoder)));
    }

    [Test, NotInParallel]
    public Task IncompatibleIndependentDeclarationCannotBorrowTheTypedCandidate()
        => WithNStudyCoordinationPeersAsync("tcp", VersionCoordinationPolicy.Manual, twoPeers: false,
            async (fixture, _, ct) =>
            {
                var (server, contracts, primary, candidate, before, after, first, _, _) = fixture;
                var (client, session, _, a, _, _, _) = first;
                var descriptor = GetDynamicModule(client, contracts.ContractAssembly).Manifest.Contracts
                    .Single(c => c.ContractId == a.Contract);
                var methods = descriptor.Methods.Select(m => m.Name == "NotifyAsync"
                    ? m with { SignatureHash = m.SignatureHash ^ 1UL } : m).ToArray();
                var channel = client.CreateSchemaChannel(descriptor.ContractName, a.Contract, a.Hash, methods);
                await channel.PrepareAsync(TimeSpan.FromSeconds(5), ct);
                var typed = session.CapturePreparedRoute(a.Contract);
                var discovered = session.CapturePreparedRoute(a.Contract, schema: true);
                Ensure((await server.StageCanaryAsync(primary, candidate)).Succeeded &&
                       await client.PrepareCanaryAsync(a.Contract, new SharpLinkWeightedGenerationRouter(), ct),
                    "the typed declaration is compatible");
                Ensure(discovered.Candidate is null && !await client.PromoteCanaryAsync(a.Contract, ct) &&
                       typed.IsOpenOn(session) && discovered.IsOpenOn(session) && typed.Candidate is not null &&
                       NStudyCount(before, "Created") == 0 && NStudyCount(after, "Created") == 0,
                    "no partial cut, business call or fallback to a different grant on a rejected signature");
                Ensure(await client.DiscardCanaryAsync(a.Contract, ct), "the typed candidate may still be discarded");
            });

    [Test, NotInParallel]
    public Task FirstSchemaPreparationJoinsAnAlreadyCommittedTypedPromotion()
        => WithNStudyCoordinationPeersAsync("tcp", VersionCoordinationPolicy.Manual, twoPeers: false,
            async (fixture, _, ct) =>
            {
                var (server, contracts, primary, candidate, _, _, first, _, _) = fixture;
                var (client, session, _, a, _, _, _) = first;
                var descriptor = GetDynamicModule(client, contracts.ContractAssembly).Manifest.Contracts
                    .Single(c => c.ContractId == a.Contract);
                var schema = client.CreateSchemaChannel(descriptor.ContractName, a.Contract, a.Hash, descriptor.Methods);
                Ensure((await server.StageCanaryAsync(primary, candidate)).Succeeded &&
                       await client.PrepareCanaryAsync(a.Contract, new SharpLinkWeightedGenerationRouter(), ct),
                    "stage the typed pair");
                var source = session.CapturePreparedRoute(a.Contract);
                var target = source.Candidate!.Target;
                Ensure(source.TryEnter(session), "hold an admitted old append");
                Task<bool> cut;
                Task preparing;
                try
                {
                    cut = client.PromoteCanaryAsync(a.Contract, ct).AsTask();
                    preparing = schema.PrepareAsync(TimeSpan.FromSeconds(5), ct).AsTask();
                    Ensure(!source.IsOpenOn(session) && !cut.IsCompleted && !preparing.IsCompleted,
                        "the view waits for control rather than failing or rebinding to R1");
                }
                finally { source.Leave(); }
                Ensure(await cut.WaitAsync(ct), "promotion completed");
                await preparing.WaitAsync(ct);
                Ensure(session.CapturePreparedRoute(a.Contract, schema: true).Target == target,
                    "the first view binds to the retained exact target");
            });
}
