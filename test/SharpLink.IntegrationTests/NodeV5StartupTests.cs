namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    private sealed class StartupPair
    {
        private readonly TaskCompletionSource _both = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _entered;

        internal Task JoinAsync(CancellationToken token)
        {
            if (Interlocked.Increment(ref _entered) == 2) _both.TrySetResult();
            return _both.Task.WaitAsync(token);
        }
    }

    private sealed class PairedDialer(IClientTransportFactory inner, StartupPair pair) : IClientTransportFactory
    {
        public async ValueTask<ITransportConnection> ConnectAsync(CancellationToken cancellationToken = default)
        {
            await pair.JoinAsync(cancellationToken);
            return await inner.ConnectAsync(cancellationToken);
        }

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    [Test]
    public async Task ListeningNodesDialEachOtherAndUseBothDirectionsOfEachSession()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var pipe = $"node-v5-mutual-{Guid.NewGuid():N}";
        var listeners = new StartupPair();
        var dialers = new StartupPair();
        var leftAccepted = new TaskCompletionSource<PeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var rightAccepted = new TaskCompletionSource<PeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        SharpLinkNode Build(string own, string other, TaskCompletionSource<PeerSession> accepted)
            => SharpLinkNode.CreateBuilder().Listen("in", async _ =>
                {
                    await listeners.JoinAsync(ct);
                    return new NamedPipeServerTransportListener(pipe + own);
                })
                .Dial("out", () => new PairedDialer(new NamedPipeClientTransportFactory(pipe + other), dialers))
                .AllowAnonymous("in", "out").OnPeerConnected(peer =>
                {
                    if (peer.TransportRole == PeerTransportRole.Listener) accepted.TrySetResult(peer);
                    return default;
                }).Build();

        await using var left = Build("a", "b", leftAccepted);
        await using var right = Build("b", "a", rightAccepted);
        await using var a = await left.CreateServiceAsync<INodeV5Counter>(new Counter(10), Expose.On("in", "out"), ct);
        await using var b = await right.CreateServiceAsync<INodeV5Counter>(new Counter(20), Expose.On("in", "out"), ct);
        await Task.WhenAll(left.StartAsync(ct), right.StartAsync(ct));
        var outgoing = await Task.WhenAll(left.ConnectAsync("out", ct), right.ConnectAsync("out", ct));
        var incoming = await Task.WhenAll(leftAccepted.Task, rightAccepted.Task).WaitAsync(ct);
        Check(left.Peers.Sessions.Count == 2 && right.Peers.Sessions.Count == 2 &&
            outgoing.All(s => s.TransportRole == PeerTransportRole.Dialer) &&
            outgoing.Concat(incoming).All(s => s.IsBidirectionalEnabled), "Missing a bidirectional session.");

        Task<int> Call(PeerSession peer, int value) => peer.GetProxy<INodeV5Counter>().Add(value, ct).AsTask();
        var results = await Task.WhenAll(Call(outgoing[0], 1), Call(incoming[1], 2),
            Call(outgoing[1], 3), Call(incoming[0], 4)).WaitAsync(ct);
        Check(results.SequenceEqual([21, 12, 13, 24]), "An endpoint used the wrong local or remote service.");
        // Closing one physical connection must retire only its two session ends.
        await outgoing[0].DisposeAsync().AsTask().WaitAsync(ct);
        while (incoming[1].IsActive) await Task.Delay(1, ct);
        Check(left.Peers.Sessions.Single() == incoming[0] && right.Peers.Sessions.Single() == outgoing[1] &&
            await Call(outgoing[1], 5) == 15 && await Call(incoming[0], 6) == 26,
            "The independent reverse connection lost a direction during shutdown.");
    }

    [Test]
    public async Task ListenerWithoutNetworkHasOnlyItsAcceptWorkerAndNoSupervisedTarget()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var listener = new FailingAcceptLoop();
        await using var node = SharpLinkNode.CreateBuilder()
            .Listen("only", _ => ValueTask.FromResult<IServerTransportListener>(listener)).AllowAnonymous("only").Build();
        await node.StartAsync(ct);
        await ExpectAsync<ArgumentException>(() => node.ConnectAsync("only", ct), _ => true);
        await ExpectAsync<ArgumentException>(() => node.CreateTargetAsync("invalid", new(["only"]), ct).AsTask(), _ => true);
        // The idle listener never accepts a transport, so both sets are stable
        // from the completion of startup until the first stop.
        Check(Workers(node).Single() is { IsCompleted: false } && Targets(node).Count == 0 &&
            node.Peers.Sessions.Count == 0, "Listener-only startup created outbound work.");
        await node.StopAsync(TimeSpan.FromSeconds(10), ct);
        Check(listener.Disposed == 1 && Workers(node).Single().IsCompletedSuccessfully,
            "The accept loop outlived its listener.");

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_workers")]
        static extern ref HashSet<Task> Workers(SharpLinkNode node);
        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_targets")]
        static extern ref Dictionary<string, RpcTarget> Targets(SharpLinkNode node);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task StopOnEitherSideOfFinalDialerPublicationDrainsExactlyOneService(bool stopFirst)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var listener = new FailingAcceptLoop();
        var released = 0;
        await using var node = SharpLinkNode.CreateBuilder()
            .Listen("in", _ => ValueTask.FromResult<IServerTransportListener>(listener))
            .Dial("out", () =>
            {
                entered.TrySetResult();
                release.Wait(ct);
                return new RollbackDialer(() => { Interlocked.Increment(ref released); return default; });
            }).AllowAnonymous("in", "out").Build();
        var start = node.StartAsync(ct);
        await entered.Task.WaitAsync(ct);
        var joined = node.StartAsync(ct);
        var instance = new Counter(1);
        try
        {
            Check(node.State == NodeState.Starting, "The final dialer did not hold the startup barrier.");
            await ExpectAsync<InvalidOperationException>(() => node.ConnectAsync("out", ct), _ => true);
            await using var service = await node.CreateServiceAsync<INodeV5Counter>(instance, Expose.On("in"), ct);
            if (!stopFirst)
            {
                release.Set();
                await Task.WhenAll(start, joined);
                Check(node.State == NodeState.Running, "Successful startup was not shared.");
            }
            var stop = node.StopAsync(TimeSpan.FromSeconds(10), ct);
            release.Set();
            if (stopFirst)
            {
                await ExpectAsync<OperationCanceledException>(() => start, _ => true);
                await ExpectAsync<OperationCanceledException>(() => joined, _ => true);
            }
            await stop.WaitAsync(ct);
            var late = await node.TryCreateServiceAsync<INodeV5Counter>(instance, Expose.On("in"), ct);
            Check(late.Code == RpcChangeCode.InvalidState && node.State == NodeState.Stopped && node.Fault == null &&
                service.Revision == 2 && service.LastChange.Retirement.ReferencesReleased && instance.Released == 0 &&
                listener.Disposed == 1 && released == 1, "A startup resource or service crossed the stop boundary.");
        }
        finally { release.Set(); }
    }
}
