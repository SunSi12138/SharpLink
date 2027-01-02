namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AutoPreparationAdmitsAReconnectedSessionOnlyAfterItsGrantAndKeepsTheOriginalStream(bool strict)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var pipe = "n5-auto-" + Guid.NewGuid().ToString("N");
        var counter = new Counter(1);
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api").Build();
        await using var service = await server.CreateServiceAsync<INodeV5Counter>(counter, Expose.On("api"), ct);
        await using var listener = new SocketServerTransportListener(new IPEndPoint(IPAddress.Loopback, 0));
        var east = RolloutIdentity("east", "read");
        await using var client = SharpLinkNode.CreateBuilder()
            .DialPipe("a", pipe).Authenticate("a", east)
            .Dial("b", () => new SocketClientTransportFactory(listener.LocalEndPoint!)).Authenticate("b", east).Build();
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        await using var first = await client.OpenSessionAsync("a", ct);
        var proxy = client.Peers.GetEndpoint("peer", "east", "read").CreateProxy<INodeV5Counter>(new()
        {
            BalancePreparedEndpoints = true,
            AutoPrepareNewConnections = true,
            RequireExplicitPreparation = strict
        });
        if (strict) await proxy.PrepareAsync(TimeSpan.FromSeconds(5), ct);
        // In ordinary mode the first call itself starts watching for new sessions.
        await using var stream = proxy.Service.Count(2, ct).GetAsyncEnumerator(ct);
        Check(await stream.MoveNextAsync() && stream.Current == 1, "The stream did not start on A.");

        var contract = client.ResolveContract(typeof(INodeV5Counter)).Contract;
        var view = WireView(contract.ContractId, contract.Methods.ToArray());
        using var exchanges = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var opening = client.OpenSessionAsync("b", ct);
        await using (var connection = await listener.AcceptAsync(ct))
        {
            var rejected = new WirePeer(connection, ct);
            await using var peer = await OpenDrainPeerAsync(opening, rejected, 3, ct);
            // Observe the unsolicited Bind before making any other call.
            (await rejected.ReadAsync(2, 0, 1)).End(view);
            // Join that same transaction on B. A's ready route cannot satisfy this observer.
            var preparing = peer.CreateProxy<INodeV5Counter>()
                .PrepareAsync(TimeSpan.FromSeconds(5), exchanges.Token).AsTask();
            try
            {
                Check(!preparing.IsCompleted, "B completed preparation before its BindAck.");
                await rejected.WriteAsync(3, 0, 1, [14, 0, 0, 0, 0, 0, 0, 0]);
                await ExpectAsync<SharpLinkException>(() => preparing, error => error.Code == SharpLinkErrorCode.NotFound);
            }
            catch
            {
                await CancelExchangesAsync(preparing);
                throw;
            }
            await rejected.WriteAsync(14, 1, 1, [7]);
            (await rejected.ReadAsync(15, 1, 1)).End([7]);
            Check(peer.IsActive, "The rejected binding closed B.");
            Check(await proxy.Service.Add(40, ct) == 41, "B's rejection displaced A.");
        }

        var reopening = client.OpenSessionAsync("b", ct);
        await using var transport = await listener.AcceptAsync(ct);
        var wire = new WirePeer(transport, exchanges.Token);
        await using var replacement = await OpenDrainPeerAsync(reopening, wire, 3, ct);
        (await wire.ReadAsync(2, 0, 1)).End(view);
        for (int i = 0; i < 3; i++)
            Check(await proxy.Service.Add(40, ct) == 41, "An unacknowledged replacement entered rotation.");

        // Grant only Add. The independent peer will see any duplicate Bind or
        // any request using a route from another session in place of the first Add.
        const long route = 0x2000001;
        var grant = new List<byte>(new byte[8]);
        foreach (var method in contract.Methods)
        {
            grant.AddRange(MethodBytes(method));
            grant.AddRange(I64(method.Name == nameof(INodeV5Counter.Add) ? route : 0));
        }
        await wire.WriteAsync(3, 0, 1, grant.ToArray());
        await ExpectReplacementAsync(1, allowInitialCallsOnA: true);
        Check(await proxy.Service.Add(40, ct) == 41, "A was lost when B joined.");
        await ExpectReplacementAsync(2, allowInitialCallsOnA: false);
        Check(counter.Produced == 1 && await stream.MoveNextAsync() && stream.Current == 2 &&
            !await stream.MoveNextAsync(), "Automatic preparation moved or terminated the open stream on A.");

        for (int i = 0; i < 2; i++)
        {
            await using var next = proxy.Service.Count(1, ct).GetAsyncEnumerator(ct);
            Check(await next.MoveNextAsync() && next.Current == 1 && !await next.MoveNextAsync(),
                "The replacement joined rotation for an ungranted method.");
        }

        async Task ExpectReplacementAsync(long id, bool allowInitialCallsOnA)
        {
            // BindAck processing and publication are asynchronous. Wait for the
            // first actual request on B without assuming a scheduler delay.
            var incoming = wire.ReadAsync(4, 0, id);
            Task<int>? call = null;
            try
            {
                while (true)
                {
                    call = proxy.Service.Add(40, exchanges.Token).AsTask();
                    if (await Task.WhenAny(incoming, call) == incoming)
                    {
                        var request = await incoming;
                        request.Request(route);
                        request.End(I32(40));
                        await wire.WriteAsync(5, 0, id, [.. new byte[8], .. I32(42)]);
                        Check(await call == 42, "The replacement's reply was lost.");
                        return;
                    }
                    Check(await call == 41 && allowInitialCallsOnA, "The prepared sessions did not alternate.");
                    await Task.Delay(5, ct);
                }
            }
            catch
            {
                await CancelExchangesAsync(incoming, call ?? Task.CompletedTask);
                throw;
            }
        }

        async Task CancelExchangesAsync(params Task[] pending)
        {
            await exchanges.CancelAsync();
            await ObserveAfterCancellationAsync(pending);
        }
    }
}
