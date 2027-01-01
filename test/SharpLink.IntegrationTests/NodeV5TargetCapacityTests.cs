using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task TargetThreeReadySessionsDoNotSatisfyTwoEndpointReadiness(bool allowDegraded)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var clock = new ManualTimeProvider();
        var pipe = "n5-threshold-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api").Build();
        await using var service = await server.CreateServiceAsync<INodeV5Counter>(new Counter(2), Expose.On("api"), ct);
        var gate = new TargetHandshakes(new NamedPipeClientTransportFactory(pipe));
        await using var node = SharpLinkNode.CreateBuilder().ConfigureRuntime(b => b.UseTimeProvider(clock))
            .DialPipe("a", pipe).Dial("b", () => gate).AllowAnonymous("a", "b").Build();
        await Task.WhenAll(server.StartAsync(ct), node.StartAsync(ct));
        await using var target = await node.CreateTargetAsync("cluster", new(["a", "b"])
        {
            MinimumReadyEndpoints = 2,
            SessionsPerEndpoint = 3,
            AllowDegraded = allowDegraded,
            RequiredContracts = [typeof(INodeV5Counter)]
        }, ct);
        await gate.AllEntered.Task.WaitAsync(ct);
        while (target.Status.ReadySessions != 3 || target.Statistics.ActiveDials != 3) await Task.Delay(1, ct);
        var ready = target.WaitForReadyAsync(TimeSpan.FromSeconds(5), ct);
        var proxy = target.GetProxy<INodeV5Counter>();
        if (allowDegraded) Check(await proxy.Add(40, ct) == 42, "An eligible degraded call was refused.");
        else await ExpectAsync<SharpLinkException>(() => proxy.Add(40, ct).AsTask(), e => e.Code == SharpLinkErrorCode.Unavailable);
        clock.Advance(TimeSpan.FromSeconds(1));
        Check(!ready.IsCompleted && target.Status is { ReadySessions: 3, ReadyEndpoints: 1, IsReady: false } &&
            target.Statistics.Selections == (allowDegraded ? 1 : 0), "A partial quorum was counted as ready or misrouted.");
        gate.Release.TrySetResult();
        await ready.WaitAsync(ct);
        Check(target.Status is { ReadyEndpoints: 2, IsReady: true } && await proxy.Add(40, ct) == 42 &&
            target.Statistics is { PeakConcurrentDials: >= 3, ReadyWaits: 1 } &&
            target.Statistics.ReadyWaitDuration == TimeSpan.FromSeconds(1), "The second handshake failed to wake the waiter.");
    }

    private sealed class TargetHandshakes(IClientTransportFactory inner) : IClientTransportFactory
    {
        private int _entered;
        internal readonly TaskCompletionSource AllEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<ITransportConnection> ConnectAsync(CancellationToken cancellationToken = default)
            => new GatedConnection(await inner.ConnectAsync(cancellationToken), this);

        public ValueTask DisposeAsync() => inner.DisposeAsync();

        private sealed class GatedConnection(ITransportConnection connection, TargetHandshakes owner)
            : ITransportConnection, ITransportSecurityHandshake
        {
            public string Id => connection.Id;
            public System.IO.Pipelines.PipeReader Input => connection.Input;
            public System.IO.Pipelines.PipeWriter Output => connection.Output;
            public EndPoint? LocalEndPoint => connection.LocalEndPoint;
            public EndPoint? RemoteEndPoint => connection.RemoteEndPoint;
            public ValueTask DisposeAsync() => connection.DisposeAsync();
            public async ValueTask AuthenticateAsync(CancellationToken cancellationToken)
            {
                if (Interlocked.Increment(ref owner._entered) == 3) owner.AllEntered.TrySetResult();
                await owner.Release.Task.WaitAsync(cancellationToken);
            }
        }
    }

    [Test]
    public async Task TargetShrinksBehindAStreamAndChargesTheOldConnectionUntilItCloses()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var pipe = "n5-shrink-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("old", pipe)
            .AllowAnonymous("old").Build();
        await using var oldService = await server.CreateServiceAsync<INodeV5Counter>(new Counter(2), Expose.On("old"), ct);
        await using var other = SharpLinkNode.CreateBuilder().ListenPipe("new", pipe + "b").AllowAnonymous("new").Build();
        await using var newService = await other.CreateServiceAsync<INodeV5Counter>(new Counter(12), Expose.On("new"), ct);
        await using var node = SharpLinkNode.CreateBuilder().DialPipe("a", pipe).DialPipe("b", pipe + "b")
            .AllowAnonymous("a", "b").UseLimits(new() { MaxTargetSurgeSessions = 1, MaxSessions = 4 }).Build();
        await Task.WhenAll(server.StartAsync(ct), other.StartAsync(ct), node.StartAsync(ct));
        await using var target = await node.CreateTargetAsync("payments", new(["a"])
        { SessionsPerEndpoint = 3, MinimumReadySessions = 3 }, ct);
        await target.WaitForReadyAsync(Timeout.InfiniteTimeSpan, ct);
        var proxy = target.GetProxy<INodeV5Counter>();
        await using var items = proxy.Count(3, ct).GetAsyncEnumerator(ct);
        Check(await items.MoveNextAsync() && items.Current == 2, "The stream did not start on the old pool.");
        var switched = await target.ReplaceAsync(new(["b"]), Timeout.InfiniteTimeSpan, cancellationToken: ct);
        while (target.Statistics.DrainedSessions != 2 || target.Statistics.DrainingSessions != 1) await Task.Delay(1, ct);
        Check(!switched.Retirement.ReferencesReleased && node.RegisteredSessionCount == 2 &&
            target.Status is { ReadySessions: 1, ReadyEndpoints: 1, Revision: 2 } &&
            await proxy.Add(30, ct) == 42, "New work escaped the reduced pool.");
        await ExpectAsync<SharpLinkException>(() =>
            target.ReplaceAsync(new(["a"]), Timeout.InfiniteTimeSpan, cancellationToken: ct).AsTask(),
            e => e.Code == SharpLinkErrorCode.Unavailable);
        Check(await items.MoveNextAsync() && items.Current == 3 && await items.MoveNextAsync() && items.Current == 4 &&
            !await items.MoveNextAsync(), "An accepted stream was cut off or migrated.");
        await switched.Retirement.WaitAsync(ct);
        Check(target.Statistics is { Selections: 2, DrainedSessions: 3, DrainingSessions: 0 } &&
            node.RegisteredSessionCount == 1, "An old connection or a selection was counted incorrectly.");
        var recovered = await target.ReplaceAsync(new(["a"]), Timeout.InfiniteTimeSpan, cancellationToken: ct);
        await recovered.Retirement.WaitAsync(ct);
        Check(await proxy.Add(40, ct) == 42, "A drained session failed to return its slot.");
    }

    [Test]
    [Arguments(0, 4, 1)]
    [Arguments(1, 4, 2)]
    [Arguments(4, 2, 2)]
    public async Task TargetRefusesAnImpossibleWarmupBeforeAnyDial(int surge, int total, int minimum)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var pipe = "n5-capacity-" + Guid.NewGuid().ToString("N");
        var blocked = new FrozenTargetDialer();
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api").Build();
        await using var node = SharpLinkNode.CreateBuilder().DialPipe("a", pipe).Dial("b", () => blocked)
            .AllowAnonymous("a", "b").UseLimits(new() { MaxTargetSurgeSessions = surge, MaxSessions = total }).Build();
        await Task.WhenAll(server.StartAsync(ct), node.StartAsync(ct));
        await using var target = await node.CreateTargetAsync("payments", new(["a"]), ct);
        await target.WaitForReadyAsync(Timeout.InfiniteTimeSpan, ct);
        try
        {
            await ExpectAsync<SharpLinkException>(() => target.ReplaceAsync(
                new(["a", "b"]) { MinimumReadyEndpoints = minimum }, Timeout.InfiniteTimeSpan, cancellationToken: ct).AsTask(),
                e => e.Code == SharpLinkErrorCode.Unavailable);
            Check(target.Status is { Revision: 1, IsReady: true } && node.RegisteredSessionCount == 1 && blocked.Count == 0,
                "The unpublishable candidate dialed or displaced a healthy generation.");
        }
        finally { blocked.Return.TrySetResult(); }
    }

    [Test]
    public async Task TargetPartialWarmupSpreadsDialsAndReleasesTheRemainingWorkersAfterPublication()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var pipe = "n5-spread-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api").Build();
        await using var node = SharpLinkNode.CreateBuilder().DialPipe("a", pipe).DialPipe("b", pipe)
            .AllowAnonymous("a", "b").UseLimits(new() { MaxTargetSurgeSessions = 2, MaxSessions = 4, MaxHandshakes = 1 }).Build();
        await Task.WhenAll(server.StartAsync(ct), node.StartAsync(ct));
        await using var target = await node.CreateTargetAsync("cluster", new(["a"]) { SessionsPerEndpoint = 2, MinimumReadySessions = 2 }, ct);
        await target.WaitForReadyAsync(Timeout.InfiniteTimeSpan, ct);
        var receipt = await target.ReplaceAsync(new(["a", "b"]) { SessionsPerEndpoint = 2, MinimumReadyEndpoints = 2 },
            Timeout.InfiniteTimeSpan, cancellationToken: ct);
        await receipt.Retirement.WaitAsync(ct);
        while (target.Status.ReadySessions != 4) await Task.Delay(1, ct);
        Check(target.Status is { ReadyEndpoints: 2, Revision: 2 } && node.RegisteredSessionCount == 4 &&
            target.Statistics is { DrainedSessions: 2, PeakConcurrentDials: 1 }, "An endpoint or dial exceeded its quota.");
    }

    [Test]
    public async Task TargetWithdrawalAndNameReuseRejectLateResolutionAndCrossClusterFallback()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        await using var east = SharpLinkNode.CreateBuilder().ListenTcp("api", IPAddress.Loopback, 0).AllowAnonymous("api").Build();
        await using var west = SharpLinkNode.CreateBuilder().ListenTcp("api", IPAddress.Loopback, 0).AllowAnonymous("api").Build();
        await using var serviceA = await east.CreateServiceAsync<INodeV5Counter>(new Counter(2), Expose.On("api"), ct);
        await using var serviceB = await west.CreateServiceAsync<INodeV5Counter>(new Counter(12), Expose.On("api"), ct);
        await Task.WhenAll(east.StartAsync(ct), west.StartAsync(ct));
        await using var node = SharpLinkNode.CreateBuilder()
            .DialTcp("a", "127.0.0.1", ((IPEndPoint)east.GetLocalEndPoint("api")!).Port)
            .DialTcp("b", "127.0.0.1", ((IPEndPoint)west.GetLocalEndPoint("api")!).Port)
            .AllowAnonymous("a", "b").Build();
        await node.StartAsync(ct);
        await using var target = await node.CreateTargetAsync("payments", new(["a"]), ct);
        await using var other = await node.CreateTargetAsync("other", new(["b"]), ct);
        await Task.WhenAll(target.WaitForReadyAsync(Timeout.InfiniteTimeSpan, ct), other.WaitForReadyAsync(Timeout.InfiniteTimeSpan, ct));
        var proxy = target.GetProxy<INodeV5Counter>();
        Check(await proxy.Add(40, ct) == 42 && await other.GetProxy<INodeV5Counter>().Add(30, ct) == 42,
            "Targets sharing an IP address were merged.");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var late = new TaskCompletionSource<NodeTargetResolution>(TaskCreationOptions.RunContinuationsAsynchronously);
        var slow = target.RefreshAsync(_ =>
        {
            entered.TrySetResult();
            return new(late.Task);
        }, Timeout.InfiniteTimeSpan, ct).AsTask();
        try
        {
            await entered.Task.WaitAsync(ct);
            var withdrawal = await target.RefreshAsync(_ => ValueTask.FromResult(new NodeTargetResolution(10, new([]))),
                Timeout.InfiniteTimeSpan, ct);
            await ExpectAsync<RpcChangeException>(() => slow.WaitAsync(ct), e => e.Code == RpcChangeCode.Conflict);
            Check(withdrawal != null && !withdrawal.Retirement.ReferencesReleased, "The blocking resolver's tail was dropped.");
            await ExpectAsync<SharpLinkException>(() => proxy.Add(30, ct).AsTask(), e => e.Code == SharpLinkErrorCode.Unavailable);
            await target.RemoveAsync(cancellationToken: ct);
            await using var next = await node.CreateTargetAsync("payments", new(["b"]), ct);
            await next.WaitForReadyAsync(Timeout.InfiniteTimeSpan, ct);
            late.TrySetResult(new(9, new(["a"])));
            await withdrawal!.Retirement.WaitAsync(ct);
            await ExpectAsync<SharpLinkException>(() => proxy.Add(30, ct).AsTask(), e => e.Code == SharpLinkErrorCode.Unavailable);
            Check(next.RegistrationId != target.RegistrationId && next.Revision == 1 && other.Statistics.Selections == 1 &&
                target.Statistics.Selections == 1 && await next.GetProxy<INodeV5Counter>().Add(30, ct) == 42,
                "A late resolution or stale proxy escaped its registration.");
        }
        finally { late.TrySetCanceled(); }
    }

    [Test]
    public async Task TargetCircuitReopensAfterOneFailedProbeAndResumesTheWholePoolOnSuccess()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var clock = new ManualTimeProvider();
        var pipe = "n5-breaker-" + Guid.NewGuid().ToString("N");
        var dial = new TargetProbeDialer(new NamedPipeClientTransportFactory(pipe));
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api").Build();
        await using var service = await server.CreateServiceAsync<INodeV5Counter>(new Counter(2), Expose.On("api"), ct);
        await using var node = SharpLinkNode.CreateBuilder().ConfigureRuntime(b => b.UseTimeProvider(clock))
            .Dial("a", () => dial).AllowAnonymous("a").Build();
        await Task.WhenAll(server.StartAsync(ct), node.StartAsync(ct));
        await using var target = await node.CreateTargetAsync("payments", new(["a"])
        {
            SessionsPerEndpoint = 3,
            MinimumReadySessions = 3,
            DialFailureThreshold = 1,
            CircuitOpenDuration = TimeSpan.FromSeconds(5),
            RequiredContracts = [typeof(INodeV5Counter)]
        }, ct);
        await dial.Initial.Task.WaitAsync(ct);
        while (target.Statistics.ActiveDials != 3) await Task.Delay(1, ct);
        dial.Fail.TrySetResult();
        await AdvanceToProbe(3);
        await dial.FirstProbe.Task.WaitAsync(ct);
        Check(dial.Count == 4 && target.Status.ReadySessions == 0, "Concurrent half-open probes escaped.");
        dial.RejectProbe.TrySetResult();
        await AdvanceToProbe(4);
        await dial.NextProbe.Task.WaitAsync(ct);
        Check(dial.Count == 5 && target.Status.ReadySessions == 0, "A failed probe closed the circuit.");
        dial.Succeed.TrySetResult();
        await target.WaitForReadyAsync(Timeout.InfiniteTimeSpan, ct);
        Check(dial.Count == 7 && target.Statistics is { ActiveDials: 0, PeakConcurrentDials: 3 } &&
            await target.GetProxy<INodeV5Counter>().Add(40, ct) == 42, "A successful probe did not refill the pool.");

        async Task AdvanceToProbe(int attempts)
        {
            // Wait for all three workers to leave the failed dial and arm either
            // jitter or the open-circuit timer before advancing the manual clock.
            while (target.Statistics.ActiveDials != 0 || clock.ActiveTimerCount != 3) await Task.Delay(1, ct);
            var due = clock.GetTimestamp() + 5 * TimeSpan.TicksPerSecond;
            clock.Advance(TimeSpan.FromSeconds(1));
            while (clock.ActiveTimerCount != 3 || clock.EarliestTimerTimestamp != due) await Task.Delay(1, ct);
            Check(dial.Count == attempts, "A worker dialed during the open period.");
            clock.Advance(TimeSpan.FromSeconds(4));
        }
    }

    private sealed class TargetProbeDialer(IClientTransportFactory inner) : IClientTransportFactory
    {
        internal int Count;
        internal readonly TaskCompletionSource Initial = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Fail = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource FirstProbe = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource RejectProbe = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource NextProbe = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Succeed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<ITransportConnection> ConnectAsync(CancellationToken cancellationToken = default)
        {
            var attempt = Interlocked.Increment(ref Count);
            if (attempt <= 3)
            {
                if (attempt == 3) Initial.TrySetResult();
                await Fail.Task.WaitAsync(cancellationToken);
                throw new IOException("Initial dial rejected.");
            }
            if (attempt == 4)
            {
                FirstProbe.TrySetResult();
                await RejectProbe.Task.WaitAsync(cancellationToken);
                throw new IOException("First probe rejected.");
            }
            if (attempt == 5)
            {
                NextProbe.TrySetResult();
                await Succeed.Task.WaitAsync(cancellationToken);
            }
            return await inner.ConnectAsync(cancellationToken);
        }
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
