using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    private static async Task<PeerSession> OpenDrainPeerAsync(Task<PeerSession> opening, WirePeer wire,
        byte capabilities, CancellationToken ct)
    {
        byte[] hello = [.. WireHello(capabilities), 1, 0, 0, 0, 0, 0];
        (await wire.ReadAsync(0, 0, 0)).End(hello);
        await wire.WriteAsync(1, 0, 0, hello);
        (await wire.ReadAsync(16, 0, 0)).End([3, 0, 0, 0, 0, 0]);
        await wire.QueryAsync(1, 0, 3, []);
        return await opening.WaitAsync(ct);
    }

    [Test]
    [Arguments("disconnect")]
    [Arguments("boundary")]
    [Arguments("confirmed")]
    public async Task GoAwayOnlySucceedsOnTheRemoteDrainedFrame(string lastFrame)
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
        var peer = await OpenDrainPeerAsync(opening, wire, 3, ct);
        var pending = peer.InitiateGoAwayAsync(ct).AsTask();
        (await wire.ReadAsync(10, 1, 0)).End(I64(0));
        (await wire.ReadAsync(11, 1, 0)).End([]);
        Check(!pending.IsCompleted, "Local Drained acknowledged the peer.");
        if (lastFrame != "disconnect") await wire.WriteAsync(10, 0, 0, I64(0));
        if (lastFrame == "confirmed")
        {
            await wire.WriteAsync(11, 0, 0, []);
            await pending.WaitAsync(ct);
            await peer.Completion.WaitAsync(ct);
            await peer.InitiateGoAwayAsync(ct);
        }
        else
        {
            await connection.DisposeAsync();
            await ExpectAsync<SharpLinkException>(() => pending.WaitAsync(ct), e => e.Code == SharpLinkErrorCode.Unavailable);
            await peer.Completion.WaitAsync(ct);
            await ExpectAsync<SharpLinkException>(() => peer.InitiateGoAwayAsync(ct).AsTask(),
                e => e.Code == SharpLinkErrorCode.Unavailable);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task PendingControlKeepsDrainedBehindItsReplyOrAbortsOnTimeout(bool unanswered)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var clock = new ManualTimeProvider();
        var limits = new NodeLimits { HandshakeTimeout = TimeSpan.FromSeconds(2) };
        await using var listener = new SocketServerTransportListener(new IPEndPoint(IPAddress.Loopback, 0));
        await using var node = SharpLinkNode.CreateBuilder()
            .Dial("wire", () => new SocketClientTransportFactory(listener.LocalEndPoint!)).AllowAnonymous("wire")
            .ConfigureRuntime(b => b.UseTimeProvider(clock)).UseLimits(limits).Build();
        await node.StartAsync(ct);
        var opening = node.OpenSessionAsync("wire", ct);
        await using var connection = await listener.AcceptAsync(ct);
        var wire = new WirePeer(connection, ct);
        var peer = await OpenDrainPeerAsync(opening, wire, 3, ct);
        var query = peer.SetResponseCompressionAsync(false, ct).AsTask();
        (await wire.ReadAsync(16, 0, 1)).End([6, 0, 9, 0, 0, 0, .. I64(1), 0]);
        var drain = peer.InitiateGoAwayAsync(ct).AsTask();
        await CheckControlFenceAsync(wire);
        Check(!drain.IsCompleted && !query.IsCompleted, "Draining abandoned an accepted control.");
        if (unanswered)
        {
            clock.Advance(limits.HandshakeTimeout);
            await ExpectAsync<SharpLinkException>(() => query.WaitAsync(ct),
                e => e.Code is SharpLinkErrorCode.DeadlineExceeded or SharpLinkErrorCode.Unavailable);
            await ExpectAsync<SharpLinkException>(() => drain.WaitAsync(ct), e => e.Code == SharpLinkErrorCode.Unavailable);
        }
        else
        {
            await wire.QueryAsync(0, 1, 6, [.. new byte[8], .. I64(1)]);
            Check(await query.WaitAsync(ct) == 1, "The in-flight control did not receive its reply.");
            (await wire.ReadAsync(11, 1, 0)).End([]);
            await wire.WriteAsync(11, 0, 0, []);
            await drain.WaitAsync(ct);
        }
        await peer.Completion.WaitAsync(ct);
    }

    private static async Task CheckControlFenceAsync(WirePeer wire)
    {
        (await wire.ReadAsync(10, 1, 0)).End(I64(0));
        await wire.WriteAsync(10, 0, 0, I64(0));
        // The reader and control lane must still make progress, without sending
        // Drained in front of the operation waiting at the test barrier.
        await wire.WriteAsync(14, 1, 1, [42]);
        (await wire.ReadAsync(15, 1, 1)).End([42]);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DrainWaitsForAnApprovalReplyAndCannotConfirmAnUnfinishedPromotion(bool accepted)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var voting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var vote = new TaskCompletionSource<RpcRollout?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var verifier = SharpLinkAuthenticator.CreateServer((_, _) => ValueTask.FromResult(
            SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("deploy"))));
        await using var listener = new SocketServerTransportListener(new IPEndPoint(IPAddress.Loopback, 0));
        await using var node = SharpLinkNode.CreateBuilder()
            .Dial("wire", () => new SocketClientTransportFactory(listener.LocalEndPoint!)).Authenticate("wire", verifier)
            .AllowCoordinatedPromotion("wire", (_, _, _) =>
            {
                voting.TrySetResult();
                return new(vote.Task.WaitAsync(ct));
            }).Build();
        await using var service = await node.CreateServiceAsync<INodeV5Counter>(new Counter(1), Expose.On("wire"), ct);
        var staged = await service.StageServiceAsync(new Counter(2), cancellationToken: ct);
        await node.StartAsync(ct);
        var opening = node.OpenSessionAsync("wire", ct);
        await using var connection = await listener.AcceptAsync(ct);
        var wire = new WirePeer(connection, ct);
        var peer = await OpenDrainPeerAsync(opening, wire, 7, ct);
        var contract = node.ResolveContract(typeof(INodeV5Counter)).Contract;
        var before = service.GetPrimaryGeneration(contract.ContractId);
        var view = WireView(contract.ContractId, contract.Methods.ToArray());
        var operation = Guid.NewGuid().ToByteArray();
        await wire.QueryAsync(1, 1, 10, [.. operation, .. Guid.NewGuid().ToByteArray(), .. Guid.NewGuid().ToByteArray(),
            .. I64(7), .. I32(1), .. I64(17), .. I32(view.Length), .. view]);
        try
        {
            await voting.Task.WaitAsync(ct);
            if (accepted)
            {
                vote.SetResult(staged);
                var reply = await wire.ReplyAsync(1, 1, 10);
                Check(reply.Take(16).SequenceEqual(operation), "The promotion vote was not accepted.");
                // No commit or confirmation follows this vote. A clean shutdown
                // would falsely claim the coordination had finished.
                await ExpectAsync<SharpLinkException>(() => peer.InitiateGoAwayAsync(ct).AsTask(),
                    e => e.Code == SharpLinkErrorCode.Unavailable);
            }
            else
            {
                var drain = peer.InitiateGoAwayAsync(ct).AsTask();
                await CheckControlFenceAsync(wire);
                vote.SetResult(null);
                (await wire.ReadAsync(16, 1, 1)).End([10, 0, 8, 0, 0, 0, 4, 0, 0, 0, 0, 0, 0, 0]);
                (await wire.ReadAsync(11, 1, 0)).End([]);
                await wire.WriteAsync(11, 0, 0, []);
                await drain.WaitAsync(ct);
            }
            await peer.Completion.WaitAsync(ct);
            Check(service.GetPrimaryGeneration(contract.ContractId) == before, "Drain promoted an uncommitted proposal.");
        }
        finally { vote.TrySetResult(null); }
    }
}
