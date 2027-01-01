using System.Diagnostics.Metrics;
using System.Text;
using SharpLink.Interop.JsonRpc;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test, NotInParallel]
    public async Task GraceExpirySignalsOnlyRetiredCallsAndNeverReleasesTheirLeasesEarly()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var pipe = "n5-retirement-" + Guid.NewGuid().ToString("N");
        var clock = new ManualTimeProvider();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var arrivals = 0;
        var signals = 0;
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api")
            .ConfigureRuntime(b => b.UseTimeProvider(clock)).Build();
        var old = new Counter(1)
        {
            Nested = async (value, token) =>
            {
                using var registration = token.Register(() =>
                {
                    _ = server.AdmissionSnapshot;
                    if (Interlocked.Increment(ref signals) == 2) cancelled.TrySetResult();
                });
                if (Interlocked.Increment(ref arrivals) == 2) entered.TrySetResult();
                await resume.Task;
                token.ThrowIfCancellationRequested();
                return value;
            }
        };
        await using var service = await server.CreateServiceAsync<INodeV5Counter>(_ => old, RpcLifetime.Singleton, Expose.On("api"), ct);
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("hub", pipe).AllowAnonymous("hub").Build();
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var peer = await client.OpenSessionAsync("hub", ct);
        var proxy = peer.GetProxy<INodeV5Counter>();
        var first = proxy.Add(10, ct).AsTask();
        var second = proxy.Add(20, ct).AsTask();
        long overdue = 0;
        var duration = new TaskCompletionSource<double>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var meter = new MeterListener();
        meter.InstrumentPublished = static (instrument, owner) =>
        {
            if (instrument.Meter.Name == "SharpLink" &&
                instrument.Name is "rpc.retirement.grace_exceeded" or "rpc.retirement.duration")
                owner.EnableMeasurementEvents(instrument);
        };
        meter.SetMeasurementEventCallback<long>((_, count, _, _) => Interlocked.Add(ref overdue, count));
        meter.SetMeasurementEventCallback<double>((_, seconds, _, _) => duration.TrySetResult(seconds));
        meter.Start();
        Retirement retirement;
        try
        {
            await entered.Task.WaitAsync(ct);
            retirement = (await service.ReplaceServiceAsync(new Counter(2), cancellationToken: ct)).Retirement;
            using var observer = new CancellationTokenSource();
            var stopped = retirement.DrainAsync(TimeSpan.FromSeconds(1), observer.Token);
            await observer.CancelAsync();
            await ExpectAsync<OperationCanceledException>(() => stopped, e => e.CancellationToken == observer.Token);
            var waiting = retirement.DrainAsync(TimeSpan.FromSeconds(1), ct);
            clock.Advance(TimeSpan.FromSeconds(1) - TimeSpan.FromTicks(1));
            Check(!waiting.IsCompleted && signals == 0 && retirement.RemainingCalls == 2,
                "Canceling an observer canceled work or shortened the grace period.");
            clock.Advance(TimeSpan.FromTicks(1));
            Check(!await waiting.WaitAsync(ct), "A blocked handler was reported released at grace expiry.");
            await cancelled.Task.WaitAsync(ct);
            Check(!await retirement.DrainAsync(TimeSpan.Zero, ct) && !retirement.ReferencesReleased &&
                retirement.RemainingCalls == 2 && old.Released == 0, "A repeated drain disposed a live generation.");
            Check(Interlocked.Read(ref overdue) == 1 && !duration.Task.IsCompleted,
                "Grace expiry must emit one event without reporting physical release.");
            var fresh = await client.OpenSessionAsync("hub", ct);
            Check(await fresh.GetProxy<INodeV5Counter>().Add(40, ct) == 42, "Cancellation escaped the retired generation.");
        }
        finally { resume.TrySetResult(); }
        foreach (var call in new[] { first, second })
            await ExpectAsync<SharpLinkException>(() => call.WaitAsync(ct), e => e.Code == SharpLinkErrorCode.Cancelled);
        await retirement.WaitAsync(ct);
        var seconds = await duration.Task.WaitAsync(ct);
        Check(double.IsFinite(seconds) && seconds >= 0 && Interlocked.Read(ref overdue) == 1,
            "Expected retirement duration after physical release and exactly one grace expiry.");
        Check(await retirement.DrainAsync(TimeSpan.Zero, ct) && retirement.ReferencesReleased &&
            retirement.RemainingCalls == 0 && old.Released == 1 && signals == 2, "Physical release was not exactly once.");
    }

    [Test]
    public async Task ChangeLookupReportsEvictionAndDrainDoesNotMaskCleanupTimeouts()
    {
        await using var node = SharpLinkNode.CreateBuilder().Build();
        var limits = new NodeAdmissionPolicy(4, 4, 4, 4);
        var first = await node.UpdateAdmissionAsync(limits);
        Check(node.TryGetChange(first.OperationId).Value == first, "Committed change was not discoverable.");
        for (var i = 0; i < 255; ++i) await node.UpdateAdmissionAsync(limits);
        Check(node.TryGetChange(first.OperationId).Succeeded, "Change history evicted an entry early.");
        var last = await node.UpdateAdmissionAsync(limits);
        Check(node.TryGetChange(first.OperationId).Code == RpcChangeCode.Unknown &&
            node.TryGetChange(last.OperationId).Value == last && node.GetChange(first.OperationId) == null,
            "The retained history lost the latest change or reported an invented result.");
        var failed = new DrainCounter();
        var retirement = new Retirement([failed]);
        var cleanup = new TimeoutException("User cleanup timed out.");
        failed.Completion.SetException(cleanup);
        await ExpectAsync<TimeoutException>(() => retirement.DrainAsync(TimeSpan.Zero), error => ReferenceEquals(error, cleanup));
    }
}

public sealed partial class JsonRpcGatewayTests
{
    [Test]
    public async Task V5RetirementCancelsTheGatewayWaitAndKeepsItsDetachedHandlerAlive()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        await using var node = SharpLinkNode.CreateBuilder().Gateway("json").AllowAnonymous("json").Build();
        var held = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var old = new JsonGateway { HeldLabel = held };
        await using var service = await node.CreateServiceAsync<IJsonGateway>(old, Expose.On("json"), ct);
        await node.StartAsync(ct);
        await using var gateway = new JsonRpcBridgeDispatcher();
        gateway.RegisterService(service, "json");
        var pending = gateway.HandleMessageAsync(Encoding.UTF8.GetBytes(Label), ct).AsTask();
        Retirement retirement;
        try
        {
            await old.Started.Task.WaitAsync(ct);
            retirement = (await service.ReplaceServiceAsync(new JsonGateway(), cancellationToken: ct)).Retirement;
            Check(!await retirement.DrainAsync(TimeSpan.Zero, ct));
            Check(Error(Parse((await pending.WaitAsync(ct))!)) == -32001);
            Check(retirement.RemainingCalls == 1 && node.AdmissionSnapshot.Active == 1 && !retirement.ReferencesReleased);
            Check((await CallAsync(gateway, Add)).GetProperty("result").GetInt32() == 42);
        }
        finally { held.TrySetResult("late result"); }
        await retirement.WaitAsync(ct);
        Check(retirement.RemainingCalls == 0 && node.AdmissionSnapshot.Active == 0 && retirement.ReferencesReleased);
    }
}
