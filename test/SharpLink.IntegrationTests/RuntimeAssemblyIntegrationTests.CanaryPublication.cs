namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    [Test]
    [NotInParallel]
    [Arguments("tcp", true, "release-only")]
    [Arguments("shared-memory", false, "release-only")]
    [Arguments("tcp", true, "before-release")]
    [Arguments("tcp", true, "after-release")]
    [Arguments("shared-memory", false, "before-release")]
    [Arguments("shared-memory", false, "after-release")]
    public Task CanaryDecisionKeepsAlreadyQueuedRequestsOnTheOriginalGrant(
        string transport, bool promote, string unregister)
    {
        var probe = new NStudyOutboundProbe(frame =>
            unregister == "before-release" && frame.Header.Type == ContractBindingWire.Release);
        return WithNStudyCoordinationPeersAsync(transport, VersionCoordinationPolicy.Manual, twoPeers: false,
            async (fixture, _, ct) =>
            {
                var (server, contracts, primary, candidate, before, after, first, _, _) = fixture;
                var (client, session, peer, a, _, receiver, sibling) = first;
                client.DisableRetry().RequirePublished();
                var selector = client.GetVersionConnections().Single();
                var policy = new SharpLinkWeightedGenerationRouter(promote ? 0 : 100);
                Ensure((await server.StageCanaryAsync(primary, candidate)).Succeeded &&
                       await client.PrepareCanaryAsync(a.Contract, policy, ct), "bind a live pair");
                server.EnableAdmissionControl(options =>
                {
                    options.AddContract(a.Contract, rule => rule.UseConcurrency(1));
                    options.MaxQueuedCalls = 1;
                    options.MaxQueuedBytes = 64 * 1024;
                    options.MaxQueueDelay = TimeSpan.FromSeconds(15);
                }).RequirePublished();
                var kernel = server.CurrentAdmissionProgramForTests!.Kernel;
                var original = session.CapturePreparedRoute(a.Contract);
                var retiring = promote ? original : original.Candidate!;
                var held = promote ? before : after;
                var survivor = promote ? after : before;
                var service = receiver.Service;
                var contract = contracts.ContractType;
                probe.StartRecording();
                var block = InvokeValueTaskAsync<int>(service, contract, "BlockAsync", ct).AsTask();
                try
                {
                    await ReadNStudyTask(held, "BlockStarted").WaitAsync(ct);
                    var queued = InvokeValueTaskAsync(service, contract, "NoReturnAsync", 17, ct).AsTask();
                    await WaitForNStudyAsync(() => kernel.QueuedCalls == 1 &&
                        probe.Flushed.Count(frame => frame.BelongsTo(retiring.Acknowledgement.Routes)) == 2, ct);
                    policy.CanaryWeightPercent = promote ? 100 : 0;
                    var decision = (promote ? client.PromoteCanaryAsync(a.Contract, ct)
                        : client.DiscardCanaryAsync(a.Contract, ct)).AsTask();
                    var assembly = promote ? primary : candidate;
                    Task<SharpLinkAssemblyUnregisterResult>? retirement = null;
                    if (unregister == "before-release")
                    {
                        await probe.FlushEntered.Task.WaitAsync(ct);
                        Ensure(peer.PreparedBindings.HasOpenTarget(retiring.Target),
                            "the server has not processed Release");
                        retirement = server.UnregisterAssemblyAsync(assembly, TimeSpan.FromSeconds(10), ct).AsTask();
                        probe.Release();
                    }
                    Ensure(await decision.WaitAsync(ct), "release the borrowed grant");
                    if (unregister != "before-release")
                        await client.QueryPeerVersionInventoryAsync(selector, ct);
                    Ensure(!queued.IsCompleted && !block.IsCompleted &&
                           !peer.PreparedBindings.HasOpenTarget(retiring.Target) &&
                           peer.PreparedBindings.Snapshot(a.Contract) == (1, 1, 2),
                        "release closed lookup while both original requests were still borrowed");
                    if (unregister == "after-release")
                        retirement = server.UnregisterAssemblyAsync(assembly, TimeSpan.FromSeconds(10), ct).AsTask();
                    Ensure(await sibling.TouchAsync(1, ct) == 101, "unrelated traffic still progresses");
                    if (retirement is not null)
                    {
                        using var caller = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        var other = server.UnregisterAssemblyAsync(assembly, TimeSpan.Zero, caller.Token).AsTask();
                        caller.Cancel();
                        await ExpectNStudyCallerCancellation(other, caller.Token, ct);
                        Ensure(!retirement.IsCompleted && GetDynamicModule(server, assembly).RemainingCalls == 1,
                            "a second waiter cannot shorten the shared drain or add a queued execution lease");
                    }
                    held.GetMethod("ReleaseBlock")!.Invoke(null, null);
                    Ensure(await block.WaitAsync(ct) == 42, "the executing call kept its physical lease");
                    await queued.WaitAsync(ct);
                    if (retirement is not null)
                        Ensure((await retirement.WaitAsync(ct)).ReferencesReleased,
                            "the unregister waiter observes both original calls exit");
                    await WaitForNStudyAsync(() => peer.PreparedBindings.Snapshot(a.Contract) == (1, 0, 0), ct);
                    Ensure(NStudyCount(held, "Notifications") == 17 && NStudyCount(survivor, "Notifications") == 0 &&
                           probe.Flushed.Count(frame => frame.BelongsTo(retiring.Acknowledgement.Routes)) == 2,
                        "the queued unary executed exactly once on the original generation");
                    await InvokeValueTaskAsync(service, contract, "NoReturnAsync", 3, ct);
                    Ensure(NStudyCount(survivor, "Notifications") == 3, "new calls use the surviving generation");
                }
                finally
                {
                    probe.Release();
                    held.GetMethod("ReleaseBlock")!.Invoke(null, null);
                }
            }, factory => new NStudyFenceTransportFactory(factory, probe));
    }

    [Test]
    [NotInParallel]
    [Arguments("tcp", true)]
    [Arguments("shared-memory", false)]
    public Task CanaryDecisionRetargetsUnpublishedCallsAcrossAllShapes(string transport, bool promote)
    {
        var probe = new NStudyOutboundProbe();
        return WithNStudyCoordinationPeersAsync(transport, VersionCoordinationPolicy.Manual, twoPeers: false,
            async (fixture, _, ct) =>
            {
                var (server, contracts, primary, candidate, before, after, first, _, _) = fixture;
                var (client, session, peer, a, _, receiver, _) = first;
                client.DisableRetry().RequirePublished();
                var router = new HeldGenerationRouter(!promote, 7, ct);
                Ensure((await server.StageCanaryAsync(primary, candidate)).Succeeded &&
                       await client.PrepareCanaryAsync(a.Contract, router, ct), "bind a live pair");
                var binds = session.ContractBindOperationForDiagnostics;
                var service = receiver.Service;
                var contract = contracts.ContractType;
                probe.StartRecording();
                Task Run(Func<Task> call) => Task.Factory.StartNew(call, ct,
                    TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();
                var calls = Task.WhenAll(
                    Run(async () => Ensure(await InvokeValueTaskAsync<int>(service, contract, "UnaryAsync", 3, ct) == 4,
                        "unary response")),
                    Run(() => InvokeValueTaskAsync(service, contract, "NoReturnAsync", 1, ct).AsTask()),
                    Run(() => InvokeValueTaskAsync(service, contract, "NotifyAsync", 2, ct).AsTask()),
                    Run(() => InvokeValueTaskAsync(service, contract, "NotifyStreamAsync", Values(4), ct).AsTask()),
                    Run(async () => Ensure(await InvokeValueTaskAsync<int>(service, contract, "ClientStreamAsync",
                        Values(3, 5), ct) == 8, "client input")),
                    Run(async () => Ensure(await CollectAsync(InvokeStream(service, contract, "ServerStreamAsync",
                        2, ct)) is [0, 1], "server output")),
                    Run(async () => Ensure(await CollectAsync(InvokeStream(service, contract, "DuplexAsync",
                        Values(3, 5), ct)) is [6, 10], "duplex")));
                try
                {
                    await router.Entered.Task.WaitAsync(ct);
                    Ensure(promote ? await client.PromoteCanaryAsync(a.Contract, ct)
                                   : await client.DiscardCanaryAsync(a.Contract, ct), "decide while routers are held");
                    await WaitForNStudyAsync(() => peer.PreparedBindings.Snapshot(a.Contract) == (1, 0, 0), ct);
                    Ensure(!probe.Flushed.Any(frame => ContractBindingWire.IsRequestFrame(frame.Header.Type)),
                        "no head was admitted before the decision");
                }
                finally { router.Release(); }

                await calls.WaitAsync(ct);
                var kept = promote ? after : before;
                var retired = promote ? before : after;
                await WaitForNStudyAsync(() => NStudyCount(kept, "Notifications") == 7 &&
                    probe.Flushed.Count(frame => ContractBindingWire.IsRequestFrame(frame.Header.Type)) >= 7 &&
                    peer.PreparedBindings.Snapshot(a.Contract) == (1, 0, 0), ct);
                var heads = probe.Flushed.Where(frame => ContractBindingWire.IsRequestFrame(frame.Header.Type)).ToArray();
                Ensure(heads.Length == 7 && heads.Select(frame => frame.Header.RequestId).Distinct().Count() == 7 &&
                       router.Count == 7 && session.ContractBindOperationForDiagnostics == binds &&
                       NStudyCount(retired, "Created") == 0 && NStudyCount(kept, "InputItemsConsumed") == 4,
                    "one selection and one published head per call, no input replay or additional Bind");
            }, factory => new NStudyFenceTransportFactory(factory, probe));
    }

    [Test]
    [NotInParallel]
    [Arguments("tcp", "NotifyAsync")]
    [Arguments("tcp", "UsePayloadAsync")]
    [Arguments("shared-memory", "NotifyBatchAsync")]
    public Task CanaryDecisionPatchesOnlyTheRouteOfAnEncodedHead(string transport, string method)
    {
        var probe = new NStudyOutboundProbe();
        var sender = new NStudyHeldCompression();
        var decoder = new NStudyCountingCompression();
        var small = method == "NotifyAsync";
        return WithNStudyCoordinationPeersAsync(transport, VersionCoordinationPolicy.Manual, twoPeers: false,
            async (fixture, _, ct) =>
            {
                var (server, contracts, primary, candidate, before, after, first, _, _) = fixture;
                var (client, session, peer, a, _, receiver, _) = first;
                client.DisableRetry().RequirePublished();
                Ensure((await server.StageCanaryAsync(primary, candidate)).Succeeded &&
                       await client.PrepareCanaryAsync(a.Contract, new SharpLinkWeightedGenerationRouter(0), ct),
                    "stage with all traffic on the primary");
                var service = receiver.Service;
                var contract = contracts.ContractType;
                probe.StartRecording();
                var call = Task.Run(async () =>
                {
                    if (small)
                        await InvokeValueTaskAsync(service, contract, method, 13, ct);
                    else if (method == "NotifyBatchAsync")
                        await InvokeValueTaskAsync(service, contract, method, new byte[4096],
                            NStudyBatchItems(1, 8, ct), NStudyBatchItems(2, 8, ct), ct);
                    else
                    {
                        var type = contracts.GetContractType("SharpLink.DynamicPlugin.DynamicPayload");
                        var payload = Activator.CreateInstance(type)!;
                        type.GetProperty("Label")!.SetValue(payload, new string('x', 4096));
                        type.GetProperty("Parent")!.SetValue(payload, payload);
                        Ensure(await InvokeValueTaskAsync<int>(service, contract, method, payload, ct) == 4096,
                            "preserve the typed body");
                    }
                }, ct);
                try
                {
                    await sender.Entered.Task.WaitAsync(ct);
                    Ensure(await client.PromoteCanaryAsync(a.Contract, ct), "promote while the compressor is held");
                    await WaitForNStudyAsync(() => peer.PreparedBindings.Snapshot(a.Contract) == (1, 0, 0), ct);
                    Ensure(!call.IsCompleted && decoder.Decoded == 0, "promotion did not join or publish the frame");
                }
                finally { sender.Release(); }

                await call.WaitAsync(ct);
                await WaitForNStudyAsync(() => NStudyCount(after, "Created") == 1 &&
                    probe.Flushed.Any(frame => ContractBindingWire.IsRequestFrame(frame.Header.Type)) &&
                    peer.PreparedBindings.Snapshot(a.Contract) == (1, 0, 0) &&
                    NStudyCount(after, "Notifications") == (small ? 13 : 0) &&
                    NStudyCount(after, "NotifiedBatchBytes") == (method == "NotifyBatchAsync" ? 4120 : 0), ct);
                var head = probe.Flushed.Single(frame => ContractBindingWire.IsRequestFrame(frame.Header.Type));
                Ensure(sender.Compressed == 1 && decoder.Decoded == (small ? 0 : 1) &&
                       head.Header.Flags.HasFlag(ProtocolV2FrameFlags.Compressed) == !small &&
                       NStudyCount(before, "Created") == 0 && ReferenceEquals(session, NStudyClientSession(client)),
                    "one compressor pass and one request on the same connection, dispatched only on the candidate");
            }, factory => new NStudyFenceTransportFactory(factory, probe),
            configureClient: builder => builder
                .UseRuntime(options => options.Compression.Providers.Add(sender))
                .UseRequestCompressionPolicy(new SharpLinkCompressionSendPolicy
                {
                    MinimumPayloadBytes = small ? 1 : 256,
                    MinimumSavingsBytes = 8,
                    MinimumSavingsRatio = 0.05
                }),
            configureServer: builder => builder.UseRuntime(options => options.Compression.Providers.Add(decoder)));
    }

    private sealed class HeldGenerationRouter(bool useCandidate, int expected, CancellationToken ct)
        : ISharpLinkGenerationRouter
    {
        private int _count;
        private readonly TaskCompletionSource _continue = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Count => Volatile.Read(ref _count);
        internal void Release() => _continue.TrySetResult();

        public bool UseCanary(in SharpLinkGenerationContext context)
        {
            if (Interlocked.Increment(ref _count) == expected)
                Entered.TrySetResult();
            _continue.Task.WaitAsync(ct).GetAwaiter().GetResult();
            return useCandidate;
        }
    }
}
