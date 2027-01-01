using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    [Arguments("remove")]
    [Arguments("replace")]
    [Arguments("stop")]
    public async Task TargetRevisionRetiresInfiniteWarmupAndResolverWithoutClockProgress(string operation)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var clock = new ManualTimeProvider();
        var dial = new FrozenTargetDialer();
        await using var node = SharpLinkNode.CreateBuilder().ConfigureRuntime(b => b.UseTimeProvider(clock))
            .Dial("wait", () => dial).AllowAnonymous("wait").Build();
        await node.StartAsync(ct);
        await using var target = await node.CreateTargetAsync("target", new([]), ct);
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resolve = new TaskCompletionSource<NodeTargetResolution>(TaskCreationOptions.RunContinuationsAsynchronously);
        var refresh = target.RefreshAsync(token =>
        {
            started.TrySetResult(token);
            return new(resolve.Task);
        }, Timeout.InfiniteTimeSpan, ct).AsTask();
        var replace = target.ReplaceAsync(new(["wait"]), Timeout.InfiniteTimeSpan, cancellationToken: ct).AsTask();
        try
        {
            var resolverToken = await started.Task.WaitAsync(ct);
            var candidateToken = await dial.Started.Task.WaitAsync(ct);
            ChangeReceipt receipt;
            if (operation == "stop")
            {
                await node.StopAsync(TimeSpan.Zero, ct);
                receipt = await target.RemoveAsync(cancellationToken: ct);
            }
            else if (operation == "remove") receipt = await target.RemoveAsync(cancellationToken: ct);
            else receipt = await target.ReplaceAsync(new([]), Timeout.InfiniteTimeSpan, cancellationToken: ct);
            foreach (var observer in new Task[] { refresh, replace })
                await ExpectAsync<RpcChangeException>(() => observer.WaitAsync(ct), ex => ex.Code == RpcChangeCode.Conflict);
            await dial.Cancelled.Task.WaitAsync(ct);
            Check(resolverToken.IsCancellationRequested && candidateToken.IsCancellationRequested,
                "An obsolete resolver or handshake still owns a live token.");
            Check(!receipt.Retirement.WhenReleased.IsCompleted, "Pending physical work escaped the target retirement.");
            dial.Return.TrySetResult();
            await dial.Returned.Task.WaitAsync(ct);
            Check(!receipt.Retirement.WhenReleased.IsCompleted, "A blocking resolver was no longer accounted for.");
            resolve.TrySetResult(new(20, new(["wait"])));
            await receipt.Retirement.WaitAsync(ct);
            Check(dial.Count == 1 && target.Revision == 2 && node.RegisteredSessionCount == 0 &&
                node.TryGetTarget("target", out _) == (operation == "replace"), "Late target work changed publication.");
        }
        finally
        {
            dial.Return.TrySetResult();
            resolve.TrySetCanceled();
        }
    }

    [Test]
    public async Task TargetExpiryCancelsWarmupAndConcurrentDisposalJoinsOnePhysicalRetirement()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var clock = new ManualTimeProvider();
        var dial = new FrozenTargetDialer();
        await using var node = SharpLinkNode.CreateBuilder().ConfigureRuntime(b => b.UseTimeProvider(clock))
            .Dial("wait", () => dial).AllowAnonymous("wait").Build();
        await node.StartAsync(ct);
        var target = await node.CreateTargetAsync("target", new([]), ct);
        try
        {
            var resolution = new NodeTargetResolution(1, new(["wait"]), clock.GetUtcNow().AddSeconds(1));
            var change = target.RefreshAsync(_ => ValueTask.FromResult(resolution), Timeout.InfiniteTimeSpan, ct).AsTask();
            await dial.Started.Task.WaitAsync(ct);
            while (!clock.HasActiveTimerAt(TimeSpan.TicksPerSecond)) await Task.Delay(1, ct);
            clock.Advance(TimeSpan.FromSeconds(1));
            await ExpectAsync<RpcChangeException>(() => change.WaitAsync(ct), e => e.Code == RpcChangeCode.Conflict);
            await dial.Cancelled.Task.WaitAsync(ct);
            Check(target.Revision == 1, "An expired target was published.");
            var joined = Enumerable.Range(0, 32).Select(_ => Task.Run(async () => await target.DisposeAsync())).ToArray();
            var removal = await target.RemoveAsync(cancellationToken: ct);
            Check(!removal.Retirement.WhenReleased.IsCompleted, "Failed candidate cleanup was dropped.");
            var released = removal.Retirement.WhenReleased;
            Check(ReferenceEquals(released, target.DisposeAsync().AsTask()),
                "Disposal did not join the physical task of the existing withdrawal.");
            await ExpectAsync<RpcChangeException>(() => target.RemoveAsync(1, ct).AsTask(),
                error => error.Code == RpcChangeCode.Conflict);
            dial.Return.TrySetResult();
            await Task.WhenAll(joined).WaitAsync(ct);
            Check(target.Revision == 2 && removal.Retirement.ReferencesReleased &&
                !node.TryGetTarget("target", out _), "Concurrent disposal did not join one removal.");
        }
        finally
        {
            dial.Return.TrySetResult();
            await target.DisposeAsync();
        }
    }

    [Test]
    public async Task TargetRedialsAfterDisconnectedPeerFailsDuringPhysicalRelease()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var pipe = "n5-redial-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api").Build();
        await using var registration = await server.CreateServiceAsync<INodeV5Counter>(new Counter(2), Expose.On("api"), ct);
        var factory = new FailingTargetTransport(new NamedPipeClientTransportFactory(pipe));
        await using var node = SharpLinkNode.CreateBuilder().Dial("hub", () => factory).AllowAnonymous("hub").Build();
        await Task.WhenAll(server.StartAsync(ct), node.StartAsync(ct));
        await using var target = await node.CreateTargetAsync("target", new(["hub"]), ct);
        await target.WaitForReadyAsync(Timeout.InfiniteTimeSpan, ct);
        var first = node.Peers.Sessions.Single();
        first.Abort();
        await ExpectAsync<IOException>(() => first.Completion.WaitAsync(ct), e => ReferenceEquals(e, factory.Failure));
        await target.WaitForReadyAsync(Timeout.InfiniteTimeSpan, ct);
        Check(factory.Count >= 2 && !node.Peers.Sessions.Contains(first) &&
            await target.GetProxy<INodeV5Counter>().Add(40, ct) == 42, "A cleanup exception killed supervision.");
    }

    private sealed class FrozenTargetDialer : IClientTransportFactory
    {
        internal int Count;
        internal readonly TaskCompletionSource<CancellationToken> Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Return = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Returned = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<ITransportConnection> ConnectAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Count);
            Started.TrySetResult(cancellationToken);
            try { await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); }
            finally
            {
                Cancelled.TrySetResult();
                await Return.Task;
                Returned.TrySetResult();
            }
            throw new InvalidOperationException("An infinite dial returned successfully.");
        }

        public ValueTask DisposeAsync() => default;
    }

    private sealed class FailingTargetTransport(IClientTransportFactory inner) : IClientTransportFactory
    {
        internal int Count;
        internal readonly IOException Failure = new("disconnected transport cleanup");
        public async ValueTask<ITransportConnection> ConnectAsync(CancellationToken cancellationToken = default)
        {
            var transport = await inner.ConnectAsync(cancellationToken);
            return Interlocked.Increment(ref Count) == 1 ? new BrokenConnection(transport, Failure) : transport;
        }
        public ValueTask DisposeAsync() => inner.DisposeAsync();

        private sealed class BrokenConnection(ITransportConnection transport, IOException failure) : ITransportConnection
        {
            public string Id => transport.Id;
            public System.IO.Pipelines.PipeReader Input => transport.Input;
            public System.IO.Pipelines.PipeWriter Output => transport.Output;
            public EndPoint? LocalEndPoint => transport.LocalEndPoint;
            public EndPoint? RemoteEndPoint => transport.RemoteEndPoint;
            public async ValueTask DisposeAsync()
            {
                await transport.DisposeAsync();
                throw failure;
            }
        }
    }
}
