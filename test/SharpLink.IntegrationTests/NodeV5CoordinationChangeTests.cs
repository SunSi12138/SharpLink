using System.IO.Pipelines;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    private sealed class CoordinationBarrier(string phase, byte initiator, CancellationToken guard)
    {
        private readonly ChangeJournal? _journal = ChangeJournal.Current;
        internal CoordinationSide Responder = null!;
        internal readonly TaskCompletionSource<RpcPromotionOffer> Proposal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Approved = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Publishing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<bool> Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal async ValueTask<RpcRollout?> ApproveAsync(PeerSession peer, RpcPromotionOffer offer, CancellationToken token)
        {
            Check(!NodeChangeGate(Responder.Node).IsHeldByCurrentThread, "The approval ran under the node lock.");
            _journal?.Step("approval", new { offer.OperationId, offer.PublisherEpoch, offer.RegistrationId, offer.Revision });
            Proposal.SetResult(offer);
            if (phase == "approval") await Resume.Task.WaitAsync(guard);
            _journal?.Stamp("approved", Responder.Stamp);
            Approved.SetResult();
            return Responder.Rollout;
        }

        // Operation 11 carries the approved target after the initiator's commit.
        // Keep it off the wire until the test lets it through. On cancellation or
        // stop the logical result must be delivered even with this flush outstanding.
        internal async ValueTask<FlushResult> WriteAsync(byte direction, PipeWriter writer,
            ReadOnlyMemory<byte> batch, CancellationToken token)
        {
            if (phase == "published" && direction == initiator)
            {
                for (var bytes = batch.Span; !bytes.IsEmpty;)
                {
                    int size = BinaryPrimitives.ReadInt32LittleEndian(bytes[4..]);
                    if (bytes[1] == (byte)PeerOp.Control && bytes[2] == initiator &&
                        BinaryPrimitives.ReadUInt16LittleEndian(bytes[16..]) == 11)
                    {
                        _journal?.Step("commitHeld", new { direction, transaction = BinaryPrimitives.ReadInt64LittleEndian(bytes[8..]) });
                        Publishing.SetResult();
                        break;
                    }
                    bytes = bytes[(16 + size)..];
                }
                if (Publishing.Task.IsCompleted && !await Resume.Task.WaitAsync(guard))
                    return new FlushResult(true, false);
            }
            return await writer.WriteAsync(batch, token);
        }
    }

    [Test, MatrixDataSource]
    public Task CoordinatedPromotionAtPublicationBarrier([Matrix(false, true)] bool reverse,
        [Matrix(false, true)] bool group, [Matrix("before", "approval", "published", "draining")] string phase,
        [Matrix("stop", "writer", "cancel")] string interruption)
        => CheckPromotionBarrier(reverse, group, phase, interruption, null);

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public Task CoordinatedPromotionObservesCancellationBeforeTheCallerCallbackReturns(bool reverse)
        => CheckPromotionBarrier(reverse, true, "approval", "cancel", null, blockCaller: true);

    private static async Task CheckPromotionBarrier(bool reverse, bool group, string phase,
        string interruption, OfferTimerClock? clock, bool blockCaller = false)
    {
        using var journal = new ChangeJournal();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var caller = new CancellationTokenSource();
        var ct = guard.Token;
        var barrier = new CoordinationBarrier(phase, (byte)(reverse ? 1 : 0), ct);
        var wire = new RecoveryWire { WriteBatch = barrier.WriteAsync };
        var verifier = SharpLinkAuthenticator.CreateServer((_, _) => ValueTask.FromResult(
            SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("peer", "shop", ["deploy"]))));
        SharpLinkNodeBuilder BuildSide(RolloutManifest manifest) => SharpLinkNode.CreateBuilder()
            .Gateway("api").AllowAnonymous("api").AllowDiscovery("api").UseGeneratedManifests([manifest]);
        var listener = new RolloutManifest();
        var dialer = new RolloutManifest();
        var serverBuilder = BuildSide(listener).Listen("peer", _ => ValueTask.FromResult<IServerTransportListener>(wire))
            .Authenticate("peer", verifier)
            .OnPeerConnected(peer => { wire.Accepted.Writer.TryWrite(peer); return default; });
        var factory = new RecoveryDialer(wire);
        var clientBuilder = BuildSide(dialer).Dial("peer", () => factory).Authenticate("peer", verifier);
        (reverse ? clientBuilder : serverBuilder).AllowCoordinatedPromotion("peer", barrier.ApproveAsync);
        if (clock != null) (reverse ? serverBuilder : clientBuilder).ConfigureRuntime(b => b.UseTimeProvider(clock));
        await using var server = serverBuilder.Build();
        await using var client = clientBuilder.Build();
        await using var service = await CoordinationSide.StageAsync(server, listener, group, ct);
        await using var callback = await CoordinationSide.StageAsync(client, dialer, group, ct);
        var local = reverse ? service : callback;
        var remote = reverse ? callback : service;
        barrier.Responder = remote;
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        await using var outgoing = await client.OpenSessionAsync("peer", ct);
        await using var incoming = await wire.Accepted.Reader.ReadAsync(ct);
        var session = reverse ? incoming : outgoing;
        await local.HoldAsync(ct);
        await remote.HoldAsync(ct);
        journal.Step("before", new { reverse, group, phase, interruption, session.State });
        journal.Stamp("local", local.Stamp);
        journal.Stamp("remote", remote.Stamp);

        var lockedReads = 0;
        void OnHash(SharpLinkNode node)
        {
            if (NodeChangeGate(node).IsHeldByCurrentThread) Interlocked.Increment(ref lockedReads);
        }
        listener.Comparing = () => OnHash(server);
        dialer.Comparing = () => OnHash(client);

        var timeout = interruption == "timeout";
        var early = phase is "before" or "approval";
        var stopped = interruption == "stop";
        var writer = interruption == "writer";
        var both = phase == "draining" || phase == "published" && writer;
        const CoordinationOutcome staged = CoordinationOutcome.Staged;
        const CoordinationOutcome promoted = CoordinationOutcome.Promoted;
        var outcome = early ? staged : promoted;
        ChangeReceipt? change = null;
        ChangeReceipt? other = null;
        RpcPromotionResult? result = null;

        void CheckRecovery(Guid operation)
        {
            var pending = local.Node.PendingRecovery(session).Single();
            journal.Step("recovery", new
            {
                pending.Local.Operation,
                local = pending.Local.Revision,
                remote = pending.Remote.Revision,
                remoteOperation = pending.Remote.Operation
            });
            local.CheckInventory(pending.Local, operation);
            remote.CheckInventory(pending.Remote, operation);
        }

        async Task InterruptAsync()
        {
            var current = local.CheckDirectory(outcome);
            remote.CheckDirectory(phase == "draining" ? promoted : staged);
            if (!early) change = current;
            journal.Step("interrupt", new { phase, interruption, session.State });
            journal.Receipt("localAtInterrupt", current);
            switch (interruption)
            {
                case "stop":
                    await local.Node.StopAsync(TimeSpan.Zero, ct);
                    Check(!session.IsActive && local.Node.State == NodeState.Stopped, "Stop left coordination open.");
                    local.CheckDirectory(outcome, removed: true);
                    journal.Step("stop", new { local.Node.State, session.IsActive });
                    break;
                case "timeout":
                    clock!.Expire();
                    journal.Step("expired");
                    break;
                case "cancel":
                    caller.Cancel();
                    journal.Step("cancel", caller.IsCancellationRequested);
                    break;
                case "writer" when phase == "before":
                    // There is no explicit revision argument. End this very
                    // rollout first, so A enters with a detached handle.
                    change = await local.Rollout.DiscardAsync(local.Stamp, ct);
                    journal.Receipt("writerB", change);
                    outcome = CoordinationOutcome.Discarded;
                    break;
                case "writer" when phase == "approval":
                    change = await local.Rollout.SetWeightAsync(100, local.Stamp, ct);
                    journal.Receipt("writerB", change);
                    outcome = CoordinationOutcome.Weighted;
                    break;
                case "writer":
                    var rejected = await local.Rollout.TryDiscardAsync(local.Stamp, ct);
                    journal.Step("writerB", new { rejected.Succeeded, rejected.Code });
                    Check(!rejected.Succeeded && rejected.Value == null && rejected.Code == RpcChangeCode.Conflict,
                        "A writer on the proposed revision superseded the promotion.");
                    break;
            }
            if (!stopped)
                Check(ReferenceEquals(local.CheckDirectory(outcome), change ?? current),
                    "The interruption lost the winning publication.");
        }

        using var releaseCaller = new ManualResetEventSlim();
        CancellationTokenRegistration registration = default;
        Task cancellation = Task.CompletedTask;
        try
        {
            if (phase == "before") await InterruptAsync();
            journal.Step("promote");
            var promotion = (clock?.Start(session, local.Rollout, caller.Token) ??
                session.PromoteTogetherAsync(local.Rollout, caller.Token).AsTask()).WaitAsync(ct);
            if (phase is "approval" or "published")
            {
                var proposal = await barrier.Proposal.Task.WaitAsync(ct);
                local.CheckOffer(proposal);
                if (phase == "published")
                {
                    await barrier.Publishing.Task.WaitAsync(ct);
                    CheckRecovery(proposal.OperationId);
                }
                Check(!promotion.IsCompleted, "Promotion finished before the blocked control was released.");
                if (blockCaller)
                {
                    // Registration is LIFO. Keep the framework callback behind
                    // application code until the approved proposal is rejected.
                    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    registration = caller.Token.Register(() =>
                    {
                        entered.SetResult();
                        releaseCaller.Wait(ct);
                    });
                    cancellation = caller.CancelAsync();
                    await entered.Task.WaitAsync(ct);
                    Check(caller.IsCancellationRequested && !cancellation.IsCompleted,
                        "The application callback must still be blocking cancellation delivery.");
                }
                else await InterruptAsync();
                if (writer || blockCaller)
                {
                    journal.Step("resume", true);
                    barrier.Resume.SetResult(true);
                }
            }

            if (early)
            {
                if (writer)
                    await ExpectAsync<RpcChangeException>(() => promotion, e => e.Code == RpcChangeCode.Conflict);
                else if (timeout)
                    await ExpectAsync<SharpLinkException>(() => promotion, e => e.Code == SharpLinkErrorCode.DeadlineExceeded);
                else if (stopped)
                    await ExpectAsync<SharpLinkException>(() => promotion, e => e.Code == SharpLinkErrorCode.Unavailable);
                else
                    await ExpectAsync<OperationCanceledException>(() => promotion,
                        e => e.CancellationToken == caller.Token && caller.IsCancellationRequested);
                journal.Step("rejected", new
                {
                    proposalObserved = barrier.Proposal.Task.IsCompleted,
                    session.IsActive,
                    caller.IsCancellationRequested
                });
                Check(barrier.Proposal.Task.IsCompleted == (phase == "approval") &&
                    session.IsActive == (phase == "before" && !stopped), "Unexpected approval or session state.");
            }
            else
            {
                result = await promotion;
                journal.Step("promotion", new
                {
                    coordinationId = result.OperationId,
                    localReceiptId = result.Local.OperationId,
                    remoteOfferId = result.Remote.OperationId,
                    result.Remote.Revision,
                    result.PeerReady,
                    result.RecoveryError
                });
                journal.Receipt("localPublished", result.Local);
                var proposal = await barrier.Proposal.Task.WaitAsync(ct);
                local.CheckOffer(proposal);
                remote.CheckOffer(result.Remote);
                var failure = timeout ? SharpLinkErrorCode.DeadlineExceeded : SharpLinkErrorCode.Unavailable;
                Check(result.OperationId == proposal.OperationId && result.OperationId == result.Remote.OperationId &&
                    result.OperationId != result.Local.OperationId && result.PeerReady == both &&
                    (both ? result.RecoveryError == null : result.RecoveryError == failure),
                    "The coordinator lost its operation, recovery status or remote target.");
                if (both)
                {
                    other = remote.CheckDirectory(promoted);
                    journal.Receipt("remotePublished", other);
                    Check(session.IsActive && result.Local.OperationId != other.OperationId &&
                        await outgoing.GetProxy<INodeV5Counter>().Add(40, ct) == 42 &&
                        await incoming.GetProxy<INodeV5Counter>().Add(40, ct) == 42,
                        "The peer confirmed without publishing both candidates.");
                    // A reply can precede the server's lease return. Only the
                    // two deliberately held calls may remain at withdrawal.
                    while (server.AdmissionSnapshot.Active > 2 || client.AdmissionSnapshot.Active > 2)
                        await Task.Delay(1, ct);
                }
                else Check(!session.IsActive, "An unreconciled session remained active.");
                if (phase == "draining") await InterruptAsync();
                Check(ReferenceEquals(result.Local, change), "The local commit was replaced before delivery.");
                CheckRolloutReceipt(local.Rollout.Owner, result.Local, 3, proposal.Contracts, immediate: false);
            }
        }
        finally
        {
            if (!barrier.Resume.Task.IsCompleted) journal.Step("resume", false);
            barrier.Resume.TrySetResult(false);
            releaseCaller.Set();
            await cancellation.WaitAsync(ct);
            await registration.DisposeAsync();
        }

        Check(caller.IsCancellationRequested == (interruption == "cancel"), "The wrong token was cancelled.");
        if (!session.IsActive) await Task.WhenAll(outgoing.Completion, incoming.Completion).WaitAsync(ct);
        // Session shutdown can complete while the application callback is
        // still resuming. Join its observation before sampling the final state.
        if (phase != "before") await barrier.Approved.Task.WaitAsync(ct);
        if (phase == "published" && (timeout || interruption == "cancel")) CheckRecovery(result!.OperationId);
        else Check(local.Node.PendingRecovery(session).Length == 0, "A settled or withdrawn operation left pending recovery.");
        journal.Step("settled", new
        {
            session.State,
            caller.IsCancellationRequested,
            pendingRecovery = local.Node.PendingRecovery(session).Length
        });
        journal.Receipt("localResult", local.Rollout.Owner.LastChange);
        journal.Receipt("remoteResult", remote.Rollout.Owner.LastChange);
        await local.FinishAsync(outcome, change, stopped, ct);
        // Zero grace can return before the transport factory is disposed.
        if (stopped && !reverse) await factory.Disposed.Task.WaitAsync(ct);
        Check(remote.Node is { State: NodeState.Running, Fault: null } &&
            local.Node.State == (stopped ? NodeState.Stopped : NodeState.Running),
            "The interruption changed the wrong node's lifecycle.");
        await remote.FinishAsync(both ? promoted : staged, other, stopped: false, ct);
        clock?.Verify();
        journal.Step("after", new
        {
            local = local.Node.State,
            remote = remote.Node.State,
            session.State,
            localRevision = local.Rollout.Owner.Revision,
            remoteRevision = remote.Rollout.Owner.Revision,
            lockedReads = Volatile.Read(ref lockedReads)
        });
        Check(Volatile.Read(ref lockedReads) == 0, "A promotion read an application manifest under the node gate.");
    }
}
