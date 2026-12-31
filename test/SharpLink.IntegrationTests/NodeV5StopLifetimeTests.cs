using System.Text;
using SharpLink.Interop.JsonRpc;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    public async Task StartupFailureRetainsRollbackFailuresInReverseAcquisitionOrder()
    {
        var startup = new InvalidOperationException("startup");
        var first = new IOException("first");
        var second = new IOException("second");
        var released = new List<Exception>();
        await using var node = SharpLinkNode.CreateBuilder()
            .Dial("first", () => new FailingRollback(first, released))
            .Dial("second", () => new FailingRollback(second, released))
            .Dial("third", () => throw startup)
            .AllowAnonymous("first", "second", "third").Build();
        var start = node.StartAsync();
        await ExpectAsync<AggregateException>(() => start, failure =>
            failure.InnerExceptions.SequenceEqual([startup, second, first]));
        await ExpectAsync<AggregateException>(() => node.StartAsync(), failure =>
            failure.InnerExceptions.SequenceEqual([startup, second, first]));
        Check(node.State == NodeState.Faulted && ReferenceEquals(node.Fault, startup) &&
            released.SequenceEqual([second, first]), "Rollback obscured the startup fault or released resources twice.");
    }

    private sealed class FailingRollback(Exception error, List<Exception> released) : IClientTransportFactory
    {
        public ValueTask<ITransportConnection> ConnectAsync(CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Startup attempted a dial.");

        public ValueTask DisposeAsync()
        {
            released.Add(error);
            return ValueTask.FromException(error);
        }
    }
}

public sealed partial class JsonRpcGatewayTests
{
    [Test]
    public async Task V5NodeStopCancelsCurrentAndDisplacedGatewayWorkAndWaitsForTheirPhysicalTails()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var clock = new ManualTimeProvider();
        await using var node = SharpLinkNode.CreateBuilder().Gateway("json").AllowAnonymous("json")
            .ConfigureRuntime(b => b.UseTimeProvider(clock)).Build();
        var hold = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var old = new JsonGateway { HeldLabel = hold };
        var current = new JsonGateway();
        await using var service = await node.CreateServiceAsync<IJsonGateway>(old, Expose.On("json"), ct);
        await node.StartAsync(ct);
        await using var gateway = new JsonRpcBridgeDispatcher();
        gateway.RegisterService(service, "json");
        try
        {
            var detached = gateway.HandleMessageAsync(Encoding.UTF8.GetBytes(Label), ct).AsTask();
            await old.Started.Task.WaitAsync(ct);
            var receipt = await service.ReplaceServiceAsync(current, cancellationToken: ct);
            var waiting = gateway.HandleMessageAsync(Encoding.UTF8.GetBytes(Wait), ct).AsTask();
            await current.Started.Task.WaitAsync(ct);
            var policy = new NodeAdmissionPolicy(4, 4, 4, 4);
            for (var i = 0; i < 256; i++) await node.UpdateAdmissionAsync(policy, cancellationToken: ct);
            Check(node.GetChange(receipt.OperationId) == null && node.AdmissionSnapshot.Active == 2);

            var stop = node.StopAsync(TimeSpan.FromSeconds(1), ct);
            while (!clock.HasActiveTimerAt(TimeSpan.TicksPerSecond)) await Task.Delay(1, ct);
            clock.Advance(TimeSpan.FromSeconds(1) - TimeSpan.FromTicks(1));
            Check(!stop.IsCompleted && !detached.IsCompleted && !waiting.IsCompleted);
            clock.Advance(TimeSpan.FromTicks(1));
            await stop.WaitAsync(ct);
            Check(Error(Parse((await detached.WaitAsync(ct))!)) == -32001);
            Check(Error(Parse((await waiting.WaitAsync(ct))!)) == -32001);
            await service.LastChange.Retirement.WaitAsync(ct);
            var dispose = node.DisposeAsync().AsTask();
            Check(node.State == NodeState.Stopped && node.AdmissionSnapshot.Active == 1 &&
                !dispose.IsCompleted && receipt.Retirement.RemainingCalls == 1 && !receipt.Retirement.ReferencesReleased);
            hold.TrySetResult("late");
            await dispose.WaitAsync(ct);
            Check(receipt.Retirement.ReferencesReleased && node.AdmissionSnapshot.Active == 0);
        }
        finally { hold.TrySetResult("late"); }
    }
}
