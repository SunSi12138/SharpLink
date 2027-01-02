namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    [Arguments(true, "ack-first")]
    [Arguments(true, "ready-first")]
    [Arguments(false, "ack-first")]
    [Arguments(false, "ready-first")]
    [Arguments(true, "duplicate-id")]
    [Arguments(true, "bind-after-ready")]
    [Arguments(true, "wrong-ack")]
    public async Task RequiredBindingsCanCrossWithoutConfusingEitherTransaction(bool dialer, string order)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = guard.Token;
        await using var listener = new SocketServerTransportListener(new IPEndPoint(IPAddress.Loopback, 0));
        await using var client = new SocketClientTransportFactory(listener.LocalEndPoint!);
        var builder = SharpLinkNode.CreateBuilder();
        if (dialer) builder.Dial("cross", () => client);
        else builder.Listen("cross", _ => ValueTask.FromResult<IServerTransportListener>(listener));
        var published = new TaskCompletionSource<PeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var node = builder.AllowAnonymous("cross").RequireContract<INodeV5Counter>("cross")
            .OnPeerConnected(peer => { published.TrySetResult(peer); return default; }).Build();
        await using var service = await node.CreateServiceAsync<INodeV5Counter>(new Counter(1), Expose.On("cross"), ct);
        await node.StartAsync(ct);
        var contract = node.ResolveContract(typeof(INodeV5Counter)).Contract;
        var opening = dialer ? node.OpenSessionAsync("cross", ct) : published.Task;
        await using var channel = dialer ? await listener.AcceptAsync(ct) : await client.ConnectAsync(ct);
        var wire = new WirePeer(channel, ct);
        byte local = (byte)(dialer ? 0 : 1);
        byte remote = (byte)(1 - local);
        byte[] greeting = [.. WireHello(3), 1, 0, 0, 0, 0, 0];
        byte[] ready = [3, 0, 0, 0, 0, 0];
        if (dialer) (await wire.ReadAsync(0, 0, 0)).End(greeting);
        await wire.WriteAsync(remote, 0, 0, greeting, fragment: true);
        if (!dialer)
        {
            (await wire.ReadAsync(1, 0, 0)).End(greeting);
            await AskAsync(1);
        }

        // Deliberately withhold our receipt until the peer has answered a
        // request in the opposite direction, with an overlapping ID space.
        (await wire.ReadAsync(2, local, 1)).End(WireView(contract.ContractId, contract.Methods.ToArray()));
        await AskAsync(dialer ? 1 : 2);
        Check(node.RegisteredSessionCount == 0 && !opening.IsCompleted && !published.Task.IsCompleted,
            "An incoming grant was mistaken for the outgoing receipt.");

        if (order is "duplicate-id" or "bind-after-ready" or "wrong-ack")
        {
            if (order == "bind-after-ready") await wire.WriteAsync(16, remote, 0, ready);
            if (order == "wrong-ack") await wire.WriteAsync(3, local, 2, new byte[8]);
            else await wire.WriteAsync(2, remote, order == "duplicate-id" ? 1 : 2, WireView(contract.ContractId, contract.Methods[0]));
            await ExpectAsync<SharpLinkException>(() => opening.WaitAsync(ct), e => e.Code == SharpLinkErrorCode.ProtocolViolation);
            Check(!published.Task.IsCompleted && node.RegisteredSessionCount == 0, "Invalid exchange published a session.");
            return;
        }

        if (order == "ready-first") await wire.WriteAsync(16, remote, 0, ready);
        var grant = new List<byte>(new byte[8]);
        long route = 0x1000001;
        foreach (var method in contract.Methods)
        {
            grant.AddRange(MethodBytes(method));
            grant.AddRange(I64(route++));
        }
        await wire.WriteAsync(3, local, 1, grant.ToArray(), fragment: true);
        if (order == "ack-first") await wire.WriteAsync(16, remote, 0, ready);
        (await wire.ReadAsync(16, local, 0)).End(ready);
        var active = await opening.WaitAsync(ct);
        Check(active.IsActive && ReferenceEquals(active, await published.Task.WaitAsync(ct)) && node.RegisteredSessionCount == 1,
            "Only a fully prepared peer should be published once.");

        async Task AskAsync(int id)
        {
            var method = contract.Methods[id - 1];
            await wire.WriteAsync(2, remote, id, WireView(contract.ContractId, method), fragment: true);
            var reply = await wire.ReadAsync(3, remote, id);
            reply.Success();
            reply.End([.. MethodBytes(method), .. I64(0x1000000 + id)]);
        }
    }
}
