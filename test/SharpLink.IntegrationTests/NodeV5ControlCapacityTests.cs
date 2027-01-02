using System.IO.Pipelines;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    public async Task OutgoingControlCapacityRejectsBeforeSendingAndRecoversAfterCancellation()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        await using var listener = new SocketServerTransportListener(new IPEndPoint(IPAddress.Loopback, 0));
        var verifier = SharpLinkAuthenticator.CreateServer((_, _) => ValueTask.FromResult(
            SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("deploy"))));
        await using var node = SharpLinkNode.CreateBuilder()
            .Dial("wire", () => new SocketClientTransportFactory(listener.LocalEndPoint!)).Authenticate("wire", verifier)
            .AllowCoordinatedPromotion("wire", static (_, _, _) => ValueTask.FromResult<RpcRollout?>(null)).Build();
        await using var service = await node.CreateServiceAsync<INodeV5Counter>(new Counter(1), Expose.On("wire"), ct);
        var staged = await service.StageServiceAsync(new Counter(2), cancellationToken: ct);
        var contract = node.ResolveContract(typeof(INodeV5Counter)).Contract;
        var primary = service.GetPrimaryGeneration(contract.ContractId);
        await node.StartAsync(ct);
        var opening = node.OpenSessionAsync("wire", ct);
        await using var connection = await listener.AcceptAsync(ct);
        var wire = new WirePeer(connection, ct);
        await using var peer = await OpenDrainPeerAsync(opening, wire, 7, ct);
        using var first = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pending = new Task<long>[8];
        for (int i = 0; i < pending.Length; i++)
        {
            pending[i] = peer.SetResponseCompressionAsync(false, i == 0 ? first.Token : ct).AsTask();
            (await wire.ReadAsync(16, 0, i + 1)).End([6, 0, 9, 0, 0, 0, .. I64(i + 1), 0]);
        }

        static bool Full(SharpLinkException e) => e.Code == SharpLinkErrorCode.ResourceExhausted &&
            e.DetailCode == SharpLinkErrorDetails.ResourceExhausted.PendingRequestCapacity;
        await ExpectAsync<SharpLinkException>(() => peer.SetResponseCompressionAsync(false, ct).AsTask(), Full);
        await ExpectAsync<SharpLinkException>(() => peer.PromoteTogetherAsync(staged, ct).AsTask(), Full);
        Check(peer.IsActive && pending.All(t => !t.IsCompleted), "An unsent query interrupted another exchange.");
        // A rejected query cannot consume a transaction number or block the opposite direction.
        await wire.WriteAsync(14, 1, 9, [42]);
        (await wire.ReadAsync(15, 1, 9)).End([42]);

        first.Cancel();
        // Inspect the exact cancellation token after completing the other
        // seven exchanges. A wrong token must not strand their observations.
        CancellationToken canceled;
        try
        {
            await pending[0].WaitAsync(ct);
            throw new InvalidOperationException("The first preference ignored cancellation.");
        }
        catch (OperationCanceledException error) when (!ct.IsCancellationRequested)
        {
            canceled = error.CancellationToken;
        }
        var offer = peer.PromoteTogetherAsync(staged, ct).AsTask();
        var proposal = await wire.ReadAsync(16, 0, 9);
        Check(proposal.Short() == 10 && proposal.Int() == proposal.Remaining, "The freed slot did not carry the proposal.");
        await wire.QueryAsync(0, 9, 10, [9, 0, 0, 0, 2, 0, 0, 0]);
        await ExpectAsync<SharpLinkException>(() => offer.WaitAsync(ct),
            e => e.Code == SharpLinkErrorCode.ResourceExhausted &&
                e.DetailCode == SharpLinkErrorDetails.ResourceExhausted.PerConnectionCallCapacity);
        Check(peer.IsActive && service.GetPrimaryGeneration(contract.ContractId) == primary,
            "A rejected proposal closed the session or promoted the candidate.");
        var next = peer.SetResponseCompressionAsync(false, ct).AsTask();
        (await wire.ReadAsync(16, 0, 10)).End([6, 0, 9, 0, 0, 0, .. I64(10), 0]);
        await wire.QueryAsync(0, 1, 6, [.. new byte[8], .. I64(1)]); // Stale, cancelled transaction.
        await wire.QueryAsync(0, 10, 6, [.. new byte[8], .. I64(10)]);
        Check(await next.WaitAsync(ct) == 10, "A late reply consumed a new transaction.");
        for (int i = 1; i < pending.Length; i++)
            await wire.QueryAsync(0, i + 1, 6, [.. new byte[8], .. I64(10)]);
        Check((await Task.WhenAll(pending.Skip(1)).WaitAsync(ct)).All(revision => revision == 10),
            "An earlier control lost its response.");
        Check(canceled == first.Token && canceled.IsCancellationRequested,
            "The canceled preference did not preserve the caller token.");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SchemaCancellationReturnsTheCallerTokenAndIgnoresItsLateReply(bool document)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        await using var listener = new SocketServerTransportListener(new IPEndPoint(IPAddress.Loopback, 0));
        await using var node = SharpLinkNode.CreateBuilder()
            .Dial("wire", () => new SocketClientTransportFactory(listener.LocalEndPoint!)).AllowAnonymous("wire").Build();
        await node.StartAsync(ct);
        var opening = node.OpenSessionAsync("wire", ct);
        await using var connection = await listener.AcceptAsync(ct);
        var wire = new WirePeer(connection, ct);
        await using var peer = await OpenDrainPeerAsync(opening, wire, 3, ct);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(ct);
        byte operation = document ? (byte)9 : (byte)8;
        Task pending = document
            ? peer.GetSchemaAsync(17, caller.Token).AsTask()
            : peer.ListSchemasAsync(caller.Token).AsTask();
        (await wire.ReadAsync(16, 0, 1)).End(
            [operation, 0, 16, 0, 0, 0, .. I64(0x01304D4843534C53), .. I64(document ? 17 : 0)]);
        await caller.CancelAsync();
        await ExpectAsync<OperationCanceledException>(() => pending.WaitAsync(ct),
            e => e.CancellationToken == caller.Token && !ct.IsCancellationRequested);
        var next = peer.SetResponseCompressionAsync(false, ct).AsTask();
        (await wire.ReadAsync(16, 0, 2)).End([6, 0, 9, 0, 0, 0, .. I64(1), 0]);
        await wire.QueryAsync(0, 1, operation, [9, 0, 0, 0, 2, 0, 0, 0]);
        await wire.QueryAsync(0, 2, 6, [.. new byte[8], .. I64(1)]);
        Check(await next.WaitAsync(ct) == 1 && peer.IsActive, "The late schema reply interrupted a new transaction.");
    }

    [Test]
    public async Task NinthIncomingControlReceivesAScopedErrorWhileBothDirectionsRemainUsable()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var votes = Enumerable.Range(0, 8).Select(_ =>
            new TaskCompletionSource<RpcRollout?>(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        var verifier = SharpLinkAuthenticator.CreateServer((_, _) => ValueTask.FromResult(
            SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("deploy"))));
        await using var listener = new SocketServerTransportListener(new IPEndPoint(IPAddress.Loopback, 0));
        await using var node = SharpLinkNode.CreateBuilder()
            .Dial("wire", () => new SocketClientTransportFactory(listener.LocalEndPoint!)).Authenticate("wire", verifier)
            .AllowCoordinatedPromotion("wire", (_, offer, token) =>
            {
                if (Interlocked.Increment(ref started) == votes.Length) ready.TrySetResult();
                return new(votes[checked((int)offer.Revision - 1)].Task.WaitAsync(token));
            }).Build();
        await node.StartAsync(ct);
        var opening = node.OpenSessionAsync("wire", ct);
        await using var connection = await listener.AcceptAsync(ct);
        var wire = new WirePeer(connection, ct);
        await using var peer = await OpenDrainPeerAsync(opening, wire, 7, ct);
        var contract = node.ResolveContract(typeof(INodeV5Counter)).Contract;
        var view = WireView(contract.ContractId, contract.Methods.ToArray());
        try
        {
            for (int i = 1; i <= votes.Length; i++)
                await wire.QueryAsync(1, i, 10, [.. Guid.NewGuid().ToByteArray(), .. Guid.NewGuid().ToByteArray(),
                    .. Guid.NewGuid().ToByteArray(), .. I64(i), .. I32(1), .. I64(17), .. I32(view.Length), .. view]);
            await ready.Task.WaitAsync(ct);
            await wire.QueryAsync(1, 9, 6, [.. I64(1), 0]);
            (await wire.ReadAsync(16, 1, 9)).End([6, 0, 8, 0, 0, 0, 9, 0, 0, 0, 2, 0, 0, 0]);
            Check(peer.IsActive, "An overload was treated as a protocol violation.");
            var opposite = peer.SetResponseCompressionAsync(false, ct).AsTask();
            (await wire.ReadAsync(16, 0, 1)).End([6, 0, 9, 0, 0, 0, .. I64(1), 0]);
            await wire.QueryAsync(0, 1, 6, [.. new byte[8], .. I64(1)]);
            Check(await opposite.WaitAsync(ct) == 1, "The busy direction blocked an independent reply.");

            var drain = peer.InitiateGoAwayAsync(ct).AsTask();
            await CheckControlFenceAsync(wire);
            for (int i = 0; i < votes.Length; i++)
            {
                votes[i].SetResult(null);
                (await wire.ReadAsync(16, 1, i + 1)).End([10, 0, 8, 0, 0, 0, 4, 0, 0, 0, 0, 0, 0, 0]);
            }
            (await wire.ReadAsync(11, 1, 0)).End([]);
            await wire.WriteAsync(11, 0, 0, []);
            await drain.WaitAsync(ct);
        }
        finally { foreach (var vote in votes) vote.TrySetResult(null); }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FinalDrainAcknowledgementHasAnInternalDeadline(bool replyBeforeDeadline)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var clock = new ManualTimeProvider();
        var limits = new NodeLimits { HandshakeTimeout = TimeSpan.FromSeconds(2) };
        var requests = new Pipe();
        var replies = new Pipe(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1));
        await using var remote = new DrainPipe(replies, requests);
        await using var node = SharpLinkNode.CreateBuilder()
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(requests, replies))).AllowAnonymous("wire")
            .ConfigureRuntime(b => b.UseTimeProvider(clock)).UseLimits(limits).Build();
        await node.StartAsync(ct);
        var wire = new WirePeer(remote, ct);
        await using var peer = await OpenDrainPeerAsync(node.OpenSessionAsync("wire", ct), wire, 3, ct);
        // Pass no cancellation token to the drain itself. The test guard bounds only the observer.
        var drain = peer.InitiateGoAwayAsync().AsTask();
        (await wire.ReadAsync(10, 1, 0)).End(I64(0));
        await wire.WriteAsync(10, 0, 0, I64(0));
        // Block the physical flush for a complete acknowledgement interval.
        // Only the send deadline can be active while our Drained is still queued.
        var held = await remote.Input.ReadAtLeastAsync(16, ct);
        try
        {
            Check(held.Buffer.Length == 16 && held.Buffer.Slice(1, 1).FirstSpan[0] == 11, "Drained was not in flight.");
            while (!clock.HasActiveTimerAt(clock.GetTimestamp() + limits.SendTimeout.Ticks)) await Task.Delay(1, ct);
            Check(!clock.HasActiveTimerAt(clock.GetTimestamp() + limits.HandshakeTimeout.Ticks),
                "The confirmation clock started before the local flush.");
            clock.Advance(limits.HandshakeTimeout);
            Check(!drain.IsCompleted, "The blocked flush consumed the acknowledgement interval.");
        }
        finally { remote.Input.AdvanceTo(held.Buffer.Start); }
        (await wire.ReadAsync(11, 1, 0)).End([]);
        while (!clock.HasActiveTimerAt(clock.GetTimestamp() + limits.HandshakeTimeout.Ticks)) await Task.Delay(1, ct);
        clock.Advance(limits.HandshakeTimeout - TimeSpan.FromTicks(1));
        await wire.WriteAsync(14, 1, 1, [42]);
        (await wire.ReadAsync(15, 1, 1)).End([42]);
        Check(!drain.IsCompleted && peer.State == PeerSessionState.Draining, "The final confirmation expired early.");
        if (replyBeforeDeadline)
        {
            await wire.WriteAsync(11, 0, 0, []);
            await drain.WaitAsync(ct);
        }
        else
        {
            clock.Advance(TimeSpan.FromTicks(1));
            await ExpectAsync<SharpLinkException>(() => drain.WaitAsync(ct), e => e.Code == SharpLinkErrorCode.Unavailable);
        }
        await peer.Completion.WaitAsync(ct);
        Check(peer.State == PeerSessionState.Closed, "A final confirmation left the session half-open.");
    }
}
