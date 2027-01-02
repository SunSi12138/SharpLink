using System.Reflection;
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

public sealed partial class NodeV5Tests
{
    // Sample only at quiescent boundaries, after all concurrent disposals have joined.
    private static int EndpointLeases(SharpLinkRuntimeContext runtime)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var owner = typeof(SharpLinkRuntimeContext).GetField("_sharing", flags)!.GetValue(runtime)!;
        return (int)owner.GetType().GetField("Endpoints", flags)!.GetValue(owner)!;
    }

    [Test]
    public async Task DisposingUnstartedNodesReturnsOnlyTheirSharedRuntimeLeases()
    {
        using var runtime = new SharpLinkRuntimeContextBuilder().Build();
        await using var first = SharpLinkNode.CreateBuilder().UseRuntimeContext(runtime).Build();
        await using var last = SharpLinkNode.CreateBuilder().UseRuntimeContext(runtime).Build();
        Check(EndpointLeases(runtime) == 2, "Each unstarted node must hold a runtime lease.");
        runtime.Dispose();
        Check(EndpointLeases(runtime) == 2, "Closing the owner reclaimed a node's lease.");
        await Task.WhenAll(first.DisposeAsync().AsTask(), first.DisposeAsync().AsTask());
        Check(EndpointLeases(runtime) == 1, "Repeated disposal must return only the first lease.");
        _ = runtime.Codecs.GetCodec<int>();
        await last.DisposeAsync();
        Check(EndpointLeases(runtime) == 0, "The last unstarted node leaked its lease.");
        await ExpectAsync<ObjectDisposedException>(() => Task.FromResult(runtime.Codecs.GetCodec<int>()), _ => true);
        Check(first.State == NodeState.Stopped && last.State == NodeState.Stopped, "Unstarted nodes did not stop.");
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    public async Task StopDuringListenerPreparationDrainsPublishedChangesAndReleasesStartWaiters(int paused)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var listeners = new[] { new FailingAcceptLoop(), new FailingAcceptLoop() };
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async ValueTask<IServerTransportListener> Prepare(int index, CancellationToken stopping)
        {
            if (index == paused)
            {
                using var registration = stopping.Register(() => cancelled.TrySetResult());
                entered.TrySetResult();
                // Return a resource even after cancellation. Rollback still owns it.
                await release.Task.WaitAsync(ct);
            }
            return listeners[index];
        }

        await using var node = SharpLinkNode.CreateBuilder()
            .Listen("first", token => Prepare(0, token)).Listen("last", token => Prepare(1, token))
            .AllowAnonymous("first", "last").Build();
        var start = node.StartAsync(ct);
        await entered.Task.WaitAsync(ct);
        var joined = node.StartAsync(ct);
        var first = new Counter(1);
        var second = new Counter(2);
        await using var service = await node.CreateServiceAsync<INodeV5Counter>(first, Expose.On("first"), ct);
        var replacement = await service.ReplaceServiceAsync(second, 1, ct);
        Task stop;
        try
        {
            Check(node.State == NodeState.Starting, "Admission opened before all listeners were ready.");
            stop = node.StopAsync(TimeSpan.FromSeconds(15), ct);
            await cancelled.Task.WaitAsync(ct);
            using var observer = new CancellationTokenSource();
            var another = node.StopAsync(TimeSpan.Zero, observer.Token);
            observer.Cancel();
            await ExpectAsync<OperationCanceledException>(() => another, e => e.CancellationToken == observer.Token);
            var late = await service.TryReplaceServiceAsync(first, cancellationToken: ct);
            Check(late.Code == RpcChangeCode.InvalidState && !stop.IsCompleted && node.State == NodeState.Draining,
                "A second observer interrupted shutdown or published a late replacement.");
        }
        finally { release.TrySetResult(); }
        await stop.WaitAsync(ct);
        foreach (var waiter in new[] { start, joined })
            await ExpectAsync<OperationCanceledException>(() => waiter, _ => true);
        var removed = await service.RemoveServiceAsync(cancellationToken: ct);
        Check(node.State == NodeState.Stopped && node.Fault == null &&
            listeners[0].Disposed == 1 && listeners[1].Disposed == paused &&
            removed.Revision == 3 && removed == service.LastChange && removed.Retirement.ReferencesReleased &&
            replacement.Retirement.ReferencesReleased && first.Released == 0 && second.Released == 0,
            "Interrupted startup did not roll back its resources and drain both service generations.");
    }

    private sealed class StopDeadlineClock : TimeProvider
    {
        public override long TimestampFrequency => 1_000_000_000;
        internal Exception? NextFailure;

        public override long GetTimestamp()
            => Interlocked.Exchange(ref NextFailure, null) is { } failure ? throw failure : 0;
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FailedStopDeadlineStillClosesTheListenerAndJoinsRetiredWork(bool oversizedGrace)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var clock = new StopDeadlineClock();
        var listener = new FailingAcceptLoop();
        var node = SharpLinkNode.CreateBuilder()
            .Listen("in", _ => ValueTask.FromResult<IServerTransportListener>(listener))
            .Gateway("api").AllowAnonymous("in", "api")
            .ConfigureRuntime(runtime => runtime.UseTimeProvider(clock)).Build();
        await using var service = await node.CreateServiceAsync<IJsonQuotaProbe>(new QuotaProbe(), Expose.On("api"), ct);
        await node.StartAsync(ct);
        var method = node.ResolveContract(typeof(IJsonQuotaProbe)).Contract.Methods.Single().MethodId;
        using var handler = new DeadlineCancellation(Timeout.InfiniteTimeSpan, clock, ct);
        await using var held = await service.AcquireGatewayAsync("api", method, new("client", null), ct, cancellation: handler);

        // Both failures precede the first wait. A finite budget just below
        // MaxValue exceeds the half-ring at 1 GHz without using saturation.
        var injected = new InvalidOperationException("Cannot sample the stop clock.");
        if (!oversizedGrace) clock.NextFailure = injected;
        var grace = oversizedGrace ? TimeSpan.FromTicks(long.MaxValue - 1) : TimeSpan.FromSeconds(5);
        var first = node.StopAsync(grace);
        var second = node.StopAsync(TimeSpan.Zero);
        try
        {
            await ExpectAsync<Exception>(() => first.WaitAsync(ct),
                e => oversizedGrace ? e is ArgumentOutOfRangeException : ReferenceEquals(e, injected));
            await ExpectAsync<Exception>(() => second.WaitAsync(ct), e => ReferenceEquals(e, first.Exception!.InnerException));
            Check(node.State == NodeState.Stopped && handler.StoppedByOwner &&
                service.LastChange.Retirement.RemainingCalls == 1, "Deadline setup skipped stop or released a live handler.");
        }
        finally
        {
            var disposing = node.DisposeAsync().AsTask();
            await held.DisposeAsync();
            try
            {
                await ExpectAsync<Exception>(() => disposing.WaitAsync(ct), e => ReferenceEquals(e, first.Exception!.InnerException));
            }
            finally { listener.Next.TrySetCanceled(); }
        }
        Check(listener.Disposed == 1 && service.LastChange.Retirement.ReferencesReleased &&
            EndpointLeases(node.RuntimeContext) == 0, "Shutdown leaked a listener, a service or the runtime lease.");
    }
}
