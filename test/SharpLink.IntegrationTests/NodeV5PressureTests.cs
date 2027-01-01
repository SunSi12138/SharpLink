using System.IO.Pipelines;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    public async Task WriterFairlyInterleavesFourLanesAndWithdrawsUnsubmittedRequests()
    {
        var limits = new NodeLimits { SendBytes = 4 * 1024 * 1024 };
        var pipe = new Pipe();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var writer = new PeerWriter(pipe.Writer, limits, 1024);
        var withdrawn = writer.Send(new(PeerOp.Request, 0, 1, []), new CancellationToken(true));
        const int perLane = 25000;
        var tasks = new List<Task>(4 * perLane);
        var kinds = new[] { PeerOp.Ping, PeerOp.Response, PeerOp.Request, PeerOp.Item };
        for (int i = 0; i < perLane; i++)
            foreach (var kind in kinds)
            {
                var length = kind switch { PeerOp.Item => 48, PeerOp.Request => 24, _ => 8 };
                tasks.Add(writer.Send(new(kind, 0, i + 2, new byte[length])));
            }
        var pump = writer.RunAsync(guard.Token);
        var count = new int[4];
        var served = new int[4];
        int maxLead = 0;
        for (int i = 0; i < tasks.Count; ++i)
        {
            var frame = await PeerFrame.ReadAsync(pipe.Reader, 1024, guard.Token);
            Check(frame.Id == 2 + count[frame.Lane]++, "Writer lost FIFO within a lane.");
            served[frame.Lane] += frame.Size;
            if (count[1] < perLane && count[2] < perLane && count[3] < perLane)
            {
                int lead = Math.Max(served[1], Math.Max(served[2], served[3])) -
                    Math.Min(served[1], Math.Min(served[2], served[3]));
                Check(lead <= 64, "Byte service diverged by more than one frame.");
                maxLead = Math.Max(maxLead, lead);
            }
            if (i == 60) Check(count.All(n => n > 0), "An always-ready lane starved another lane.");
        }
        await Task.WhenAll(tasks).WaitAsync(guard.Token);
        while (writer.ResidentBytes != 0) await Task.Delay(1, guard.Token);
        Check(withdrawn.IsCanceled && count.All(n => n == perLane), "Work survived withdrawal or was dropped.");
        Console.WriteLine($"RFC511 fixed framesPerLane={perLane} maxBusinessLeadBytes={maxLead} residentBytes={writer.ResidentBytes}");
        await guard.CancelAsync();
        await ExpectAsync<OperationCanceledException>(() => pump, _ => true);
        await pipe.Writer.CompleteAsync();
        await pipe.Reader.CompleteAsync();
    }

    [Test]
    public async Task RateWindowIsNotResetByPolicyChangesOrAdditionalSessions()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var pipe = "n5-rate-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api").Build();
        await using var registration = await server.CreateServiceAsync<INodeV5Counter>(new Counter(2), Expose.On("api"), ct);
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("hub", pipe).AllowAnonymous("hub").Build();
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var first = (await client.OpenSessionAsync("hub", ct)).GetProxy<INodeV5Counter>();
        var other = (await client.OpenSessionAsync("hub", ct)).CreateProxy<INodeV5Counter>();
        await other.PrepareAsync(TimeSpan.FromSeconds(3), ct);
        var policy = new NodeAdmissionPolicy(8, 8, 8, 8, MaxCallsPerSecond: 1);
        await server.UpdateAdmissionAsync(policy, cancellationToken: ct);
        Check(await first.Add(40, ct) == 42, "First committed call failed.");
        await server.UpdateAdmissionAsync(policy, cancellationToken: ct);
        await ExpectAsync<SharpLinkException>(() => other.Service.Add(40, ct).AsTask(), error =>
            error.Code == SharpLinkErrorCode.ResourceExhausted && error.DetailCode == SharpLinkErrorDetails.ResourceExhausted.AdmissionRate);
        await server.UpdateAdmissionAsync(policy with { MaxQueue = 1 }, cancellationToken: ct);
        Check(await other.Service.Add(40, ct) == 42, "A queued call did not wake when the rate window opened.");
        Check(server.AdmissionSnapshot.Queued == 0, "Rate waiter leaked.");
    }

    [Test]
    public async Task StreamCreditsReserveSessionBytesAndDoNotBlockUnrelatedUnaryCalls()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var pipe = "n5-credit-" + Guid.NewGuid().ToString("N");
        var instance = new Counter(2);
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api").Build();
        await using var registration = await server.CreateServiceAsync<INodeV5Counter>(instance, Expose.On("api"), ct);
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("hub", pipe).AllowAnonymous("hub")
            .UseLimits(new() { MaxPayloadBytes = 4096, ReceiveBytes = 4096 }).Build();
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var peer = await client.OpenSessionAsync("hub", ct);
        var proxy = peer.GetProxy<INodeV5Counter>();
        var enumerators = Enumerable.Range(0, 20).Select(_ => proxy.Count(100, ct).GetAsyncEnumerator(ct)).ToArray();
        try
        {
            var pending = enumerators.Select(e => e.MoveNextAsync().AsTask()).ToArray();
            Check((await Task.WhenAll(pending)).All(value => value), "Starved an output stream.");
            Check(await proxy.Add(40, ct) == 42, "Slow consumers stalled unrelated calls.");
            Check(instance.Produced == 20 && peer.ReservedStreamBytes == 0, "Producer ran without credit.");
        }
        finally
        {
            foreach (var enumerator in enumerators) await enumerator.DisposeAsync();
        }
        while (server.AdmissionSnapshot.Active > 0) await Task.Delay(5, ct);
        Check(peer.IsActive && peer.ReservedStreamBytes == 0, "Session failed to recover reservations.");
    }

    [Test]
    public async Task GraceExpiryLeavesUncooperativeMethodOwnedUntilPhysicalCompletion()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var pipe = "n5-grace-" + Guid.NewGuid().ToString("N");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var instance = new Counter(2)
        {
            Nested = (_, _) => { entered.TrySetResult(); return new(release.Task); }
        };
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api").Build();
        await using var registration = await server.CreateServiceAsync<INodeV5Counter>(_ => instance, RpcLifetime.Call, Expose.On("api"), ct);
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("hub", pipe).AllowAnonymous("hub").Build();
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var proxy = (await client.OpenSessionAsync("hub", ct)).GetProxy<INodeV5Counter>();
        var call = proxy.Add(40, ct).AsTask();
        try
        {
            await entered.Task.WaitAsync(ct);
            await server.StopAsync(TimeSpan.Zero, ct);
            var dispose = server.DisposeAsync().AsTask();
            Check(server.State == NodeState.Stopped && !dispose.IsCompleted && instance.Released == 0,
                "Logical stop released an executing service.");
            await ExpectAsync<RpcDeliveryException>(() => call, error => error.OutcomeUnknown);
        }
        finally { release.TrySetResult(42); }
        await server.DisposeAsync().AsTask().WaitAsync(ct);
        Check(instance.Released == 1 && server.AdmissionSnapshot.Active == 0, "Physical tail leaked.");
    }
}
