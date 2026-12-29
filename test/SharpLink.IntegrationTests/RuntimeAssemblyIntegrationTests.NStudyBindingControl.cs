namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    [Test]
    [NotInParallel]
    [Arguments("tcp", true)]
    [Arguments("shared-memory", true)]
    [Arguments("tcp", false)]
    [Arguments("shared-memory", false)]
    public Task ContractWarmupWakesAfterExclusiveBindingControlSettles(string transport, bool coordinated)
    {
        // Block the client's exact Bind, leaving the server writer free to deliver
        // its last manifest before either waiter starts.
        var writer = new NStudyOutboundProbe(frame => frame.Header.Type == ContractBindingWire.Bind);
        return WithNStudyCoordinationPeersAsync(transport, VersionCoordinationPolicy.Manual, twoPeers: false,
            async (fixture, _, ct) =>
            {
                var (server, contracts, oldAssembly, newAssembly, _, _, peer, _, _) = fixture;
                ISharpLinkClient client = peer.Client;
                ISharpLinkServer publicServer = server;
                var local = client.GetLocalContract(contracts.ContractAssembly, peer.A.Contract);
                var initialBinds = peer.Session.ContractBindOperationForDiagnostics;
                var generation = peer.Client.GetRemoteManifestGenerationForDiagnostics(peer.Session);
                var expectedGeneration = coordinated ? generation + 2 : generation;
                static ValueTask<SharpLinkVersionDecision> Approve(SharpLinkVersionChange _, CancellationToken __)
                    => ValueTask.FromResult(SharpLinkVersionDecision.Approve);

                try
                {
                    Task exclusive;
                    if (coordinated)
                    {
                        var participant = new SharpLinkVersionParticipant(publicServer.GetVersionPeers().Single(),
                            SharpLinkVersionInitiator.Server);
                        writer.StartRecording();
                        var joining = client.JoinVersionChangeAsync(local, participant, Approve, ct).AsTask();
                        var replacing = publicServer.ReplaceAssemblyCoordinatedAsync(oldAssembly, newAssembly,
                            peer.A.Contract, [participant], TimeSpan.FromSeconds(10), Approve, ct).AsTask();
                        await writer.FlushEntered.Task.WaitAsync(ct);
                        EnsureReplacementReleased((await replacing.WaitAsync(ct)).Replacement, "server drained R1");
                        // Publishing R2 and releasing R1 each advance the registry once.
                        // Both broadcasts can coalesce into a single final snapshot.
                        await WaitForNStudyAsync(() =>
                            peer.Client.GetRemoteManifestGenerationForDiagnostics(peer.Session) == expectedGeneration, ct);
                        exclusive = joining;
                    }
                    else
                    {
                        Ensure(await peer.Client.ReleasePreparedContractAsync(peer.A.Contract, ct), "retire the pin");
                        var channel = (SharpLinkClient.PreparedContractSite)client.CreateContractChannel(local);
                        writer.StartRecording();
                        exclusive = channel.PrepareExactAsync(new(peer.A.Authority, peer.A.Contract, peer.A.Hash,
                            peer.A.Target), TimeSpan.FromSeconds(5), ct).AsTask();
                        await writer.FlushEntered.Task.WaitAsync(ct);
                    }

                    var warmup = client.WaitForContractsReadyAsync([contracts.ContractType],
                        TimeSpan.FromSeconds(5), ct).AsTask();
                    using var canceled = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    var sibling = client.WaitForContractsReadyAsync([contracts.ContractType],
                        TimeSpan.FromSeconds(5), canceled.Token).AsTask();
                    Ensure(!warmup.IsCompleted && !sibling.IsCompleted && !exclusive.IsCompleted &&
                        peer.Session.ContractBindOperationForDiagnostics == initialBinds + 1,
                        "both waiters are blocked behind the same exclusive Bind");
                    canceled.Cancel();
                    try
                    {
                        await sibling.WaitAsync(ct);
                        throw new InvalidOperationException("The canceled waiter unexpectedly completed.");
                    }
                    catch (OperationCanceledException error) when (error.CancellationToken == canceled.Token) { }

                    writer.Release();
                    await exclusive.WaitAsync(ct);
                    await warmup.WaitAsync(ct);
                    var receipt = peer.Session.CapturePreparedRoute(peer.A.Contract).Acknowledgement;
                    Ensure(receipt.Target == (coordinated ? server.ReadVersionTarget(newAssembly, peer.A.Contract) : peer.A.Target) &&
                        peer.Client.GetRemoteManifestGenerationForDiagnostics(peer.Session) == expectedGeneration &&
                        peer.Session.ContractBindOperationForDiagnostics == initialBinds + 1 &&
                        await InvokeValueTaskAsync<int>(peer.Receiver.Service, contracts.ContractType, "UnaryAsync", 41, ct) == 42,
                        "warmup sees the published pin without another manifest, Bind or reconnect");
                }
                finally { writer.Release(); }
            }, factory => new NStudyFenceTransportFactory(factory, writer));
    }

    [Test]
    [NotInParallel]
    [Arguments("tcp", true)]
    [Arguments("shared-memory", true)]
    [Arguments("tcp", false)]
    [Arguments("shared-memory", false)]
    public Task NStudyOrdinaryPrepareDoesNotDisconnectAnOverlappingVersionChange(string transport, bool beforeReady)
    {
        var writer = new NStudyOutboundProbe(frame => beforeReady
            ? frame.Header.Type == ContractBindingWire.BindAck
            : frame.Control is { Phase: VersionCoordinationPhase.Activated });
        return WithNStudyCoordinationPeersAsync(transport, VersionCoordinationPolicy.Manual, twoPeers: false,
            (fixture, trace, ct) => VerifyBindingControlAsync(fixture, trace, writer, beforeReady, ct),
            decorateServerTransport: listener => new NStudyFenceListener(listener, writer));
    }

    private static async Task VerifyBindingControlAsync(NStudyCoordinationFixture fixture,
        NStudyTrace trace, NStudyOutboundProbe writer, bool beforeReady, CancellationToken ct)
    {
        var (server, contracts, oldAssembly, newAssembly, _, _, peer, _, _) = fixture;
        ISharpLinkClient client = peer.Client;
        ISharpLinkServer publicServer = server;
        var participant = new SharpLinkVersionParticipant(publicServer.GetVersionPeers().Single(),
            SharpLinkVersionInitiator.Server);
        var local = client.GetLocalContract(contracts.ContractAssembly, peer.A.Contract);
        var extra = client.CreateProxy<IConnectionBehaviorService>();
        var approves = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var vote = new TaskCompletionSource<SharpLinkVersionDecision>(TaskCreationOptions.RunContinuationsAsynchronously);

        static ValueTask<SharpLinkVersionDecision> Approve(SharpLinkVersionChange _, CancellationToken __)
            => ValueTask.FromResult(SharpLinkVersionDecision.Approve);
        async ValueTask<SharpLinkVersionDecision> HoldApproval(SharpLinkVersionChange _, CancellationToken token)
        {
            approves.TrySetResult();
            return await vote.Task.WaitAsync(token);
        }

        var initialBinds = peer.Session.ContractBindOperationForDiagnostics;
        try
        {
            writer.StartRecording();
            var joining = client.JoinVersionChangeAsync(local, participant, beforeReady ? HoldApproval : Approve, ct).AsTask();
            var replacing = StartReplacement();
            if (beforeReady)
            {
                await approves.Task.WaitAsync(ct);
                var preparing = extra.PrepareAsync(TimeSpan.FromSeconds(5), ct).AsTask();
                await writer.FlushEntered.Task.WaitAsync(ct);
                Ensure(!preparing.IsCompleted && peer.Session.ContractBindOperationForDiagnostics == initialBinds + 1,
                    "ordinary Prepare owns the in-flight Bind before approval");
                vote.TrySetResult(SharpLinkVersionDecision.Approve);
                var refusal = await joining.WaitAsync(ct);
                Ensure(!refusal.Resumed && refusal.DeclineReason == SharpLinkVersionDeclineReason.SourceUnavailable &&
                       peer.Session.IsConnected && peer.Session.CapturePreparedBinding(peer.A.Contract) == peer.A.BindingId,
                    "local binding occupancy settles this attempt before removing the original grant");
                writer.Release();
                await preparing.WaitAsync(ct);
                var unchanged = await replacing.WaitAsync(ct);
                Ensure(!unchanged.Replacement.Succeeded && unchanged.Peers.Single().DeclineReason == refusal.DeclineReason &&
                       await InvokeValueTaskAsync<int>(peer.Receiver.Service, contracts.ContractType, "UnaryAsync", 1, ct) == 2 &&
                       await peer.Sibling.TouchAsync(1, ct) == 101,
                    "the peer receives the decline and the original Session still serves both prepared contracts");
                trace.Record("PendingPrepareDeclinesBeforeFreezingOriginalRoute", peer.A, peer.B);
                joining = client.JoinVersionChangeAsync(local, participant, Approve, ct).AsTask();
                replacing = StartReplacement();
            }
            else
            {
                await writer.FlushEntered.Task.WaitAsync(ct);
                try
                {
                    await extra.PrepareAsync(TimeSpan.FromSeconds(5), ct);
                    throw new InvalidOperationException("An ordinary Bind must not take activation's binding control.");
                }
                catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.ResourceExhausted) { }
                Ensure(peer.Session.IsConnected && !joining.IsCompleted &&
                       peer.Session.ContractBindOperationForDiagnostics == initialBinds,
                    "busy ordinary preparation sends no Bind while the exact activation is outstanding");
                writer.Release();
            }
            var resumed = await joining.WaitAsync(ct);
            var replacement = await replacing.WaitAsync(ct);
            EnsureReplacementReleased(replacement.Replacement, "the accepted attempt releases the original group");
            await extra.PrepareAsync(TimeSpan.FromSeconds(5), ct);
            var r2 = peer.Session.CapturePreparedRoute(peer.A.Contract).Acknowledgement;
            Ensure(resumed.Resumed && r2.Authority == peer.A.Authority && r2.Target != peer.A.Target &&
                   ReferenceEquals(peer.Session, NStudyClientSession(peer.Client)) &&
                   peer.Session.ContractBindOperationForDiagnostics == initialBinds + 2 &&
                   await InvokeValueTaskAsync<int>(peer.Receiver.Service, contracts.ContractType, "UnaryAsync", 3, ct) == 4 &&
                   await peer.Sibling.TouchAsync(2, ct) == 102 && await extra.Service.PingAsync(3) == 4,
                "exact R2 and ordinary preparation both complete on the original Session; prepared traffic stays usable");
            trace.Record("VersionAndOrdinaryPrepareFinishOnTheSameSession", r2, peer.B);
        }
        finally
        {
            vote.TrySetResult(SharpLinkVersionDecision.Reject);
            writer.Release();
        }

        Task<SharpLinkServerVersionChangeResult> StartReplacement() =>
            publicServer.ReplaceAssemblyCoordinatedAsync(oldAssembly, newAssembly, peer.A.Contract,
                [participant], TimeSpan.FromSeconds(10), Approve, ct).AsTask();
    }

    [Test]
    [NotInParallel]
    [Arguments("tcp")]
    [Arguments("shared-memory")]
    public Task NStudyTimedOutPrepareReleasesItsExactGrantAfterActivation(string transport)
    {
        var clock = new SharpLink.UnitTests.Runtime.ManualTimeProvider();
        var writer = new NStudyOutboundProbe(frame => frame.Control is { Phase: VersionCoordinationPhase.Activated });
        return WithNStudyCoordinationPeersAsync(transport, VersionCoordinationPolicy.Manual, twoPeers: false,
            async (fixture, trace, ct) =>
            {
                var (server, contracts, oldAssembly, newAssembly, _, _, peer, _, _) = fixture;
                ISharpLinkClient client = peer.Client;
                ISharpLinkServer publicServer = server;
                var participant = new SharpLinkVersionParticipant(publicServer.GetVersionPeers().Single(),
                    SharpLinkVersionInitiator.Server);
                var local = client.GetLocalContract(contracts.ContractAssembly, peer.A.Contract);
                var site = peer.Client.CreatePreparedContractSite<IConnectionBehaviorService>();
                var bound = new TaskCompletionSource<ContractBindAck>(TaskCreationOptions.RunContinuationsAsynchronously);
                site.BeforePublishingPreparationForTests = (ack, token) =>
                {
                    bound.TrySetResult(ack);
                    return new ValueTask(Task.Delay(Timeout.InfiniteTimeSpan, token));
                };
                static ValueTask<SharpLinkVersionDecision> Approve(SharpLinkVersionChange _, CancellationToken __)
                    => ValueTask.FromResult(SharpLinkVersionDecision.Approve);

                try
                {
                    var preparing = site.PrepareAsync(TimeSpan.FromSeconds(2), ct).AsTask();
                    var ack = await bound.Task.WaitAsync(ct);
                    writer.StartRecording();
                    var joining = client.JoinVersionChangeAsync(local, participant, Approve, ct).AsTask();
                    var replacing = publicServer.ReplaceAssemblyCoordinatedAsync(oldAssembly, newAssembly,
                        peer.A.Contract, [participant], TimeSpan.FromSeconds(10), Approve, ct).AsTask();
                    await writer.FlushEntered.Task.WaitAsync(ct);
                    // Expire the shared Prepare as well as its shorter caller
                    // wait; the version control has a separate longer budget.
                    clock.Advance(RpcSession.ContractBindingTimeout);
                    try
                    {
                        await preparing.WaitAsync(ct);
                        throw new InvalidOperationException("The ordinary Prepare must honor its deadline.");
                    }
                    catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.DeadlineExceeded) { }
                    Ensure(peer.Session.IsConnected && !joining.IsCompleted &&
                           peer.Session.HasPreparedBinding(ack.Contract, ack.BindingId),
                        "a local deadline leaves the installed grant for exact cleanup without interrupting activation");
                    trace.Record("OrdinaryPrepareDeadlineDoesNotCloseTheActivatingSession", peer.A, ack);

                    writer.Release();
                    Ensure((await joining.WaitAsync(ct)).Resumed, "the same physical session resumes after the deadline");
                    EnsureReplacementReleased((await replacing.WaitAsync(ct)).Replacement, "normal activation retires R1");
                    await WaitForNStudyAsync(() => !peer.Session.HasPreparedBinding(ack.Contract, ack.BindingId) &&
                        peer.ServerConnection.PreparedBindings.Snapshot() == (2, 0, 0), ct);
                    var r2 = peer.Session.CapturePreparedRoute(peer.A.Contract).Acknowledgement;
                    Ensure(r2.Authority == ack.Authority && r2.BindingId != ack.BindingId &&
                           ReferenceEquals(peer.Session, NStudyClientSession(peer.Client)) &&
                           await InvokeValueTaskAsync<int>(peer.Receiver.Service, contracts.ContractType, "UnaryAsync", 3, ct) == 4 &&
                           await peer.Sibling.TouchAsync(2, ct) == 102,
                        "only the timed-out grant is reclaimed; R2 and the prepared sibling keep serving on the same Session");
                    trace.Record("ExpiredGrantIsReleasedWhileTheSameSessionServesR2", r2, peer.B);
                }
                finally
                {
                    site.BeforePublishingPreparationForTests = null;
                    writer.Release();
                }
            },
            configureClient: builder => builder.UseTimeProvider(clock),
            decorateServerTransport: listener => new NStudyFenceListener(listener, writer));
    }
}
