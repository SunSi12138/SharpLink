using System.IO.Pipelines;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    public async Task UnwritableTransportFailsInFlightAndQueuedFramesAtSendDeadline()
    {
        var clock = new ManualTimeProvider();
        var limits = new NodeLimits { SendTimeout = TimeSpan.FromSeconds(2) };
        var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1));
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var writer = new PeerWriter(pipe.Writer, limits, 1024, clock);
        var first = writer.Send(new(PeerOp.Request, 0, 1, new byte[16]));
        var pump = writer.RunAsync(guard.Token);
        var control = writer.Send(new(PeerOp.Cancel, 0, 1, []));
        clock.Advance(limits.SendTimeout - TimeSpan.FromTicks(1));
        Check(!first.IsCompleted && !control.IsCompleted, "A blocked write completed before its deadline.");
        clock.Advance(TimeSpan.FromTicks(1));
        await ExpectAsync<RpcDeliveryException>(() => first.WaitAsync(guard.Token), error => error.OutcomeUnknown);
        await ExpectAsync<SharpLinkException>(() => control.WaitAsync(guard.Token), error => error.Code == SharpLinkErrorCode.Unavailable);
        await ExpectAsync<OperationCanceledException>(() => pump, _ => !guard.IsCancellationRequested);
        await ExpectAsync<SharpLinkException>(() => writer.Send(new(PeerOp.Ping, 0, 1, [])),
            error => error.Code == SharpLinkErrorCode.Unavailable);
        await pipe.Writer.CompleteAsync();
        await pipe.Reader.CompleteAsync();
    }

    [Test]
    public async Task RequiredTargetRejectsPartialMethodGrantsWithoutBreakingOrdinaryProxies()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var pipe = "n5-partial-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api").Build();
        await using var registration = await server.CreateServiceAsync<INodeV5Counter>(new Counter(1),
            Expose.On("api").RequireMethodScope(nameof(INodeV5Counter.Count), "read"), ct);
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("hub", pipe).AllowAnonymous("hub").Build();
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var fixedPeer = await client.OpenSessionAsync("hub", ct);
        Check(await fixedPeer.GetProxy<INodeV5Counter>().Add(41, ct) == 42, "Failed authorized partial bind.");
        var contract = client.ResolveContract(typeof(INodeV5Counter)).Contract;
        var view = new ContractView(contract.ContractId, default, contract.Methods);
        var routes = await fixedPeer.Bind(view);
        await ExpectAsync<SharpLinkException>(() => { routes.RequireAll(view); return Task.CompletedTask; },
            error => error.Code == SharpLinkErrorCode.AuthorizationDenied);

        await using var target = await client.CreateTargetAsync("all", new(["hub"])
            { RequiredContracts = [typeof(INodeV5Counter)] }, ct);
        await ExpectAsync<TimeoutException>(() => target.WaitForReadyAsync(TimeSpan.FromMilliseconds(500), ct), _ => true);
        Check(!target.Status.IsReady && target.Status.ReadySessions == 0, "A partial grant qualified a required contract.");
    }

    [Test]
    public async Task TargetRemovalInvalidatesAnUnsubmittedWriterTurn()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var name = "n5-retire-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", name).AllowAnonymous("api").Build();
        await using var registration = await server.CreateServiceAsync<INodeV5Counter>(new Counter(1), Expose.On("api"), ct);
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("hub", name).AllowAnonymous("hub").Build();
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        await using var target = await client.CreateTargetAsync("all", new(["hub"]), ct);
        await target.WaitForReadyAsync(TimeSpan.FromSeconds(5), ct);
        var peer = target.Current.SelectSessions().Single();
        var contract = client.ResolveContract(typeof(INodeV5Counter)).Contract;
        var routes = await peer.Bind(new(contract.ContractId, default, contract.Methods));
        var choice = new RouteSelection(routes, target, [routes]);
        Check(choice.CanSubmit, "Ready target rejected before removal.");
        var pipe = new Pipe();
        var writer = new PeerWriter(pipe.Writer, client.Limits, 1024);
        var pending = writer.Send(new(PeerOp.Request, 0, 1, new byte[16]), selection: choice);
        await target.RemoveAsync(cancellationToken: ct);
        var pump = writer.RunAsync(ct);
        await ExpectAsync<RpcDeliveryException>(() => pending.WaitAsync(ct), error => !error.OutcomeUnknown);
        Check(!pipe.Reader.TryRead(out _), "An unsubmitted request escaped a removed target.");
        await guard.CancelAsync();
        await ExpectAsync<OperationCanceledException>(() => pump, _ => true);
        await pipe.Writer.CompleteAsync();
        await pipe.Reader.CompleteAsync();
    }
}
