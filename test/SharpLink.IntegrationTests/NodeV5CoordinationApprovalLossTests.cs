using System.Collections.Concurrent;
using System.IO.Pipelines;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task LostApprovalReplyAllowsFreshPromotionAndIndependentStreamRetirement(bool reverse)
    {
        using var journal = new ChangeJournal();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = guard.Token;
        var wire = new RecoveryWire { Initiator = (byte)(reverse ? 1 : 0) };
        var identity = RolloutIdentity("shop", "deploy");
        var listener = SharpLinkNode.CreateBuilder()
            .Listen("api", _ => ValueTask.FromResult<IServerTransportListener>(wire))
            .Authenticate("api", identity)
            .OnPeerConnected(peer => { wire.Accepted.Writer.TryWrite(peer); return default; });
        var dialer = SharpLinkNode.CreateBuilder().Dial("hub", () => new RecoveryDialer(wire))
            .Authenticate("hub", identity);
        RpcRollout? approved = null;
        var proposals = new ConcurrentQueue<Guid>();
        (reverse ? dialer : listener).AllowCoordinatedPromotion(reverse ? "hub" : "api", (_, offer, _) =>
        {
            proposals.Enqueue(offer.OperationId);
            return ValueTask.FromResult(approved);
        });
        await using var server = listener.Build();
        await using var client = dialer.Build();
        var oldService = new Counter(1);
        var oldCallback = new Counter(2);
        await using var service = await server.CreateServiceAsync<INodeV5Counter>(
            _ => oldService, RpcLifetime.Singleton, Expose.On("api"), ct);
        await using var callback = await client.CreateServiceAsync<INodeV5Counter>(
            _ => oldCallback, RpcLifetime.Singleton, Expose.On("hub"), ct);
        var staged = await service.StageServiceAsync(new Counter(11), cancellationToken: ct);
        var back = await callback.StageServiceAsync(new Counter(22), cancellationToken: ct);
        var local = reverse ? staged : back;
        approved = reverse ? back : staged;
        var first = service.LastChange;
        var second = callback.LastChange;
        var contract = first.AffectedContracts.Single();
        var primary = service.GetPrimaryGeneration(contract);
        var prior = callback.GetPrimaryGeneration(contract);
        var target = staged.GetCandidateGeneration(contract);
        var returnTarget = back.GetCandidateGeneration(contract);

        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        await using var outgoing = await client.OpenSessionAsync("hub", ct);
        await using var incoming = await wire.Accepted.Reader.ReadAsync(ct);
        await using var sibling = await client.OpenSessionAsync("hub", ct);
        await using var other = await wire.Accepted.Reader.ReadAsync(ct);
        var releaseService = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCallback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        static async IAsyncEnumerable<int> Inputs(Task release, [EnumeratorCancellation] CancellationToken token)
        {
            yield return 10;
            await release.WaitAsync(token);
            yield return 20;
        }

        // The sibling holds both old generations across disconnect, reconnect and retry.
        await using var forward = sibling.GetProxy<INodeV5Counter>()
            .Map(Inputs(releaseService.Task, ct), ct).GetAsyncEnumerator(ct);
        await using var backward = other.GetProxy<INodeV5Counter>()
            .Map(Inputs(releaseCallback.Task, ct), ct).GetAsyncEnumerator(ct);
        try
        {
            Check(await forward.MoveNextAsync() && forward.Current == 11 &&
                await backward.MoveNextAsync() && backward.Current == 12, "The original streams used a candidate.");

            // Unlike dropping the proposal, fail the responder's successful op 10
            // reply after the approval was installed but before either publication.
            PromotionTarget? lost = null;
            wire.WriteBatch = (direction, writer, batch, token) =>
            {
                for (var bytes = batch.Span; !bytes.IsEmpty;)
                {
                    int size = BinaryPrimitives.ReadInt32LittleEndian(bytes[4..]);
                    if (direction != wire.Initiator && bytes[2] == wire.Initiator && bytes[1] == (byte)PeerOp.Control &&
                        BinaryPrimitives.ReadUInt16LittleEndian(bytes[16..]) == 10)
                    {
                        var result = PeerFrame.ReadResult(bytes.Slice(22, size - 6).ToArray(), out _);
                        lost = PromotionTarget.Decode(result.ToArray(), 1);
                        return ValueTask.FromException<FlushResult>(new IOException("Approval reply lost."));
                    }
                    bytes = bytes[(16 + size)..];
                }
                return writer.WriteAsync(batch, token);
            };
            var session = reverse ? incoming : outgoing;
            await ExpectAsync<SharpLinkException>(() => session.PromoteTogetherAsync(local, ct).AsTask(),
                e => e.Code == SharpLinkErrorCode.Unavailable && !ct.IsCancellationRequested);
            await Task.WhenAll(outgoing.Completion, incoming.Completion).WaitAsync(ct);
            wire.WriteBatch = null;
            var operation = proposals.Single();
            Check(lost != null && lost.Offer.OperationId == operation &&
                lost.Offer.RegistrationId == approved.RegistrationId &&
                lost.Generations.Single() == (reverse ? returnTarget : target).Generation,
                "The interrupted message was not the approved target.");
            journal.Step("lostApproval", new { operation, serviceReleased = oldService.Released, callbackReleased = oldCallback.Released });
            journal.Receipt("serviceAfterDisconnect", service.LastChange);
            journal.Receipt("callbackAfterDisconnect", callback.LastChange);
            Check(ReferenceEquals(service.LastChange, first) && ReferenceEquals(callback.LastChange, second) &&
                service.GetPrimaryGeneration(contract) == primary && callback.GetPrimaryGeneration(contract) == prior &&
                staged.GetCandidateGeneration(contract) == target && back.GetCandidateGeneration(contract) == returnTarget &&
                server.PendingRecovery(other).Length == 0 && client.PendingRecovery(sibling).Length == 0 &&
                oldService.Released == 0 && oldCallback.Released == 0,
                "Lost approval changed the inventory or left a recovery obligation.");

            await using var next = await client.OpenSessionAsync("hub", ct);
            await using var accepted = await wire.Accepted.Reader.ReadAsync(ct);
            var a = next.GetProxy<INodeV5Counter>();
            var b = accepted.GetProxy<INodeV5Counter>();
            Check(wire.Checks == 0 && proposals.Count == 1 && await a.Add(0, ct) == 1 && await b.Add(0, ct) == 2,
                "Reconnect replayed an uncommitted proposal.");
            var retry = await (reverse ? accepted : next).PromoteTogetherAsync(local, ct);
            journal.Step("retry", new { retry.OperationId, retry.PeerReady, retry.RecoveryError });
            journal.Receipt("servicePromoted", service.LastChange);
            journal.Receipt("callbackPromoted", callback.LastChange);
            Check(retry.OperationId != operation && proposals.SequenceEqual([operation, retry.OperationId]) &&
                retry.PeerReady && retry.RecoveryError == null &&
                ReferenceEquals(retry.Local, (reverse ? service : callback).LastChange) &&
                service.GetPrimaryGeneration(contract) == target && callback.GetPrimaryGeneration(contract) == returnTarget &&
                await a.Add(0, ct) == 11 && await b.Add(0, ct) == 22,
                "A new approval did not publish both original candidates.");

            var left = service.LastChange.Retirement;
            var right = callback.LastChange.Retirement;
            Check(left.RemainingStreams == 1 && right.RemainingStreams == 1 &&
                !left.WhenReleased.IsCompleted && !right.WhenReleased.IsCompleted &&
                oldService.Released == 0 && oldCallback.Released == 0,
                "Peer readiness released a live generation.");
            releaseService.SetResult();
            Check(await forward.MoveNextAsync() && forward.Current == 21 && !await forward.MoveNextAsync(),
                "The server stream switched implementations.");
            await left.WaitAsync(ct);
            journal.Drain("serviceReleased", left);
            journal.Drain("callbackStillHeld", right);
            Check(left.ReferencesReleased && oldService.Released == 1 &&
                !right.WhenReleased.IsCompleted && right.RemainingStreams == 1 && oldCallback.Released == 0,
                "The two old generations did not drain independently.");
            releaseCallback.SetResult();
            Check(await backward.MoveNextAsync() && backward.Current == 22 && !await backward.MoveNextAsync(),
                "The callback stream switched implementations.");
            await right.WaitAsync(ct);
            journal.Drain("callbackReleased", right);
            Check(right.ReferencesReleased && left.RemainingCalls == 0 && right.RemainingCalls == 0 &&
                oldService.Released == 1 && oldCallback.Released == 1, "An old singleton did not retire exactly once.");
        }
        finally
        {
            releaseService.TrySetResult();
            releaseCallback.TrySetResult();
        }
    }
}
