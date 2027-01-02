using System.IO.Pipelines;

namespace SharpLink.IntegrationTests;

[RpcContract]
public interface INodeV5Counter : IService
{
    ValueTask<int> Add(int value, CancellationToken cancellationToken = default);
    IAsyncEnumerable<int> Count(int count, CancellationToken cancellationToken = default);
    ValueTask<int> Sum(IAsyncEnumerable<int> first, IAsyncEnumerable<int> second, CancellationToken cancellationToken = default);
    IAsyncEnumerable<int> Map(IAsyncEnumerable<int> items, CancellationToken cancellationToken = default);
    [Oneway, NonCancellable] ValueTask Observe(int value);
}

public sealed partial class NodeV5Tests
{
    private sealed class Counter(int offset) : INodeV5Counter, IAsyncDisposable
    {
        internal int Released;
        internal int Produced;
        internal readonly TaskCompletionSource<int> Observed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Func<int, CancellationToken, ValueTask<int>>? Nested;

        public ValueTask<int> Add(int value, CancellationToken cancellationToken = default)
            => Nested?.Invoke(value + offset, cancellationToken) ?? ValueTask.FromResult(value + offset);

        public async IAsyncEnumerable<int> Count(int count, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            for (var i = 0; i < count; i++)
            {
                await Task.Yield();
                cancellationToken.ThrowIfCancellationRequested();
                Interlocked.Increment(ref Produced);
                yield return i + offset;
            }
        }

        public async ValueTask<int> Sum(IAsyncEnumerable<int> first, IAsyncEnumerable<int> second, CancellationToken cancellationToken = default)
        {
            int sum = 0;
            await foreach (var value in first.WithCancellation(cancellationToken)) sum += value;
            await foreach (var value in second.WithCancellation(cancellationToken)) sum += value;
            return sum;
        }

        public async IAsyncEnumerable<int> Map(IAsyncEnumerable<int> items, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await foreach (var value in items.WithCancellation(cancellationToken)) yield return offset + value;
        }

        public ValueTask Observe(int value) { Observed.TrySetResult(value); return default; }
        public ValueTask DisposeAsync() { Interlocked.Increment(ref Released); return default; }
    }

    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    private static async Task ExpectAsync<T>(Func<Task> action, Func<T, bool> expected) where T : Exception
    {
        try { await action(); }
        catch (T error) when (expected(error))
        {
            ChangeJournal.Current?.Error("expectedError", error);
            return;
        }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    [Test]
    public async Task TwoDirectionsShareTransportButKeepSeparateRouteAndRequestIds()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        using var runtime = new SharpLinkRuntimeContextBuilder().Build();
        var accept = new TaskCompletionSource<PeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = SharpLinkNode.CreateBuilder().ListenTcp("tcp", IPAddress.Loopback, 0)
            .AllowAnonymous("tcp").UseRuntimeContext(runtime).UseLimits(new NodeLimits { MaxCalls = 1 })
            .OnPeerConnected(peer => { accept.TrySetResult(peer); return default; }).Build();
        var serverInstance = new Counter(10);
        await using var service = await server.CreateServiceAsync<INodeV5Counter>(serverInstance, Expose.On("tcp"), ct);
        await Task.WhenAll(server.StartAsync(ct), server.StartAsync(ct));
        var port = ((IPEndPoint)server.GetLocalEndPoint("tcp")!).Port;
        await using var client = SharpLinkNode.CreateBuilder().DialTcp("server", "127.0.0.1", port)
            .AllowAnonymous("server").UseRuntimeContext(runtime).Build();
        runtime.Dispose();
        await client.StartAsync(ct);
        var local = new Counter(20);
        await using var callback = await client.CreateServiceAsync<INodeV5Counter>(local, Expose.On("server"), ct);
        var sessions = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => client.ConnectAsync("server", ct)));
        var remote = await accept.Task.WaitAsync(ct);
        Check(sessions.Distinct().Count() == 1 && server.Peers.Sessions.Count == 1, "Shared dial failed.");
        var proxy = sessions[0].CreateProxy<INodeV5Counter>(new() { RequireExplicitPreparation = true });
        await ExpectAsync<SharpLinkException>(() => proxy.Service.Add(1, ct).AsTask(), e => e.Code == SharpLinkErrorCode.NotPrepared);
        await Task.WhenAll(Enumerable.Range(0, 100).Select(_ => proxy.PrepareAsync(TimeSpan.FromSeconds(5), ct).AsTask()));
        serverInstance.Nested = remote.GetProxy<INodeV5Counter>().Add;
        Check(await proxy.Service.Add(12, ct) == 42, "Reverse callback failed.");
        var sum = await proxy.Service.Sum(local.Count(2, ct), local.Count(3, ct), ct);
        Check(sum == 104, "Input streams did not half-close independently.");
        var values = new List<int>();
        await foreach (var value in proxy.Service.Map(local.Count(2, ct), ct)) values.Add(value);
        Check(values.SequenceEqual([30, 31]), "Duplex result was reordered.");
        await proxy.Service.Observe(42);
        Check(await serverInstance.Observed.Task.WaitAsync(ct) == 42, "Notification did not arrive.");
        await Task.WhenAll(server.StopAsync(TimeSpan.FromSeconds(2), ct), client.StopAsync(TimeSpan.FromSeconds(2), ct));
        await ExpectAsync<SharpLinkException>(() => proxy.Service.Add(1, ct).AsTask(), e => e.Code == SharpLinkErrorCode.Unavailable);
        Check(serverInstance.Released == 0 && local.Released == 0, "Borrowed instances must not be disposed.");
    }

    [Test]
    public async Task ReplacementPreservesOldStreamUntilPhysicalRelease()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        var pipe = "node-v5-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("local", pipe).AllowAnonymous("local").Build();
        await server.StartAsync(ct);
        var old = new Counter(5);
        await using var service = await server.CreateServiceAsync<INodeV5Counter>(_ => old, RpcLifetime.Singleton, Expose.On("local"), ct);
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("api", pipe).AllowAnonymous("api").Build();
        await client.StartAsync(ct);
        var session = await client.ConnectAsync("api", ct);
        var proxy = session.GetProxy<INodeV5Counter>();
        await using var stream = proxy.Count(3, ct).GetAsyncEnumerator(ct);
        Check(await stream.MoveNextAsync() && stream.Current == 5, "No initial item.");
        var change = await service.ReplaceServiceAsync(new Counter(30), expectedRevision: 1, cancellationToken: ct);
        Check(old.Produced == 1 && change.Retirement.RemainingStreams == 1 && !change.Retirement.ReferencesReleased,
            "The producer ran without credit or the lease was released early.");
        using var observation = new CancellationTokenSource();
        observation.Cancel();
        await ExpectAsync<OperationCanceledException>(() => change.Retirement.WaitAsync(observation.Token), _ => true);
        Check(await stream.MoveNextAsync() && stream.Current == 6, "Old stream switched generations.");
        Check(await proxy.Add(12, ct) == 42, "New call did not use the new generation.");
        await stream.DisposeAsync();
        await change.Retirement.WaitAsync(ct);
        Check(old.Released == 1 && change.Retirement.ReferencesReleased, "Physical release lost or repeated.");
        var removed = await service.RemoveServiceAsync(change.Revision, ct);
        await removed.Retirement.WaitAsync(ct);
        Check(ReferenceEquals(removed, await service.RemoveServiceAsync(cancellationToken: ct)), "Withdrawal is not idempotent.");
        await using var next = await server.CreateServiceAsync<INodeV5Counter>(new Counter(1), Expose.On("local"), ct);
        await service.DisposeAsync();
        Check(next.RegistrationId != service.RegistrationId && next.Revision == 1, "A stale handle removed the replacement.");
    }

    [Test]
    public async Task RevisionAndRolloutConflictHaveOneWinner()
    {
        await using var node = SharpLinkNode.CreateBuilder().Gateway("one").Gateway("two").AllowAnonymous("one", "two").Build();
        await using var owner = await node.CreateServiceAsync<INodeV5Counter>(new Counter(0), Expose.On("one"));
        var duplicate = await node.TryCreateServiceAsync<INodeV5Counter>(new Counter(1), Expose.On("two"));
        Check(duplicate.Code == RpcChangeCode.AlreadyExists, "Exposure is not a second service namespace.");
        var rollout = await owner.StageServiceAsync(new Counter(100), 1);
        var denied = await owner.TryReplaceServiceAsync(new Counter(7));
        Check(denied.Code == RpcChangeCode.RolloutInProgress, "A staged generation was overwritten.");
        var weight = await rollout.SetWeightAsync(100);
        Check(node.GetChange(weight.OperationId) == weight && weight.PublisherEpoch == node.PublisherEpoch, "Receipt lost.");
        await rollout.PromoteAsync(weight.Revision);
        await node.StartAsync();
        var revision = owner.Revision;
        var results = await Task.WhenAll(
            Task.Run(async () => await owner.TryReplaceServiceAsync(new Counter(1), revision)),
            Task.Run(async () => await owner.TryRemoveServiceAsync(revision)));
        Check(results.Count(r => r.Succeeded) == 1 && results.Count(r => r.Code == RpcChangeCode.Conflict) == 1,
            "Two writers committed the same revision.");
    }

    [Test]
    public Task FailedStartReturnsAllListenersAndFaultsNode() => QueueCallDuringStartupAsync(fail: true);

    [Test]
    public Task QueuedCallRunsOnceAfterTheLastListenerBinds() => QueueCallDuringStartupAsync(fail: false);

    private sealed class StartupListener : IServerTransportListener
    {
        private readonly SocketServerTransportListener _inner = new(new IPEndPoint(IPAddress.Loopback, 0));
        internal int Accepts, Disposals;
        public EndPoint? LocalEndPoint => _inner.LocalEndPoint;
        public ValueTask<ITransportConnection> AcceptAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Accepts);
            return _inner.AcceptAsync(cancellationToken);
        }
        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref Disposals);
            return _inner.DisposeAsync();
        }
    }

    private static async Task QueueCallDuringStartupAsync(bool fail)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        using var occupied = new TcpListener(IPAddress.Loopback, 0);
        occupied.Start();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        StartupListener first = null!;
        await using var node = SharpLinkNode.CreateBuilder()
            .Listen("a", _ => ValueTask.FromResult<IServerTransportListener>(first = new StartupListener()))
            .Listen("b", async _ =>
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(ct);
                return new SocketServerTransportListener(fail ? occupied.LocalEndpoint : new IPEndPoint(IPAddress.Loopback, 0));
            }).AllowAnonymous("a", "b").Build();
        int activations = 0, calls = 0;
        var instance = new Counter(1)
        {
            Nested = (value, _) => { Interlocked.Increment(ref calls); return ValueTask.FromResult(value); }
        };
        await using var service = await node.CreateServiceAsync<INodeV5Counter>(_ =>
        {
            Interlocked.Increment(ref activations);
            return instance;
        }, RpcLifetime.Singleton, Expose.On("a"), ct);
        var contract = node.ResolveContract(typeof(INodeV5Counter)).Contract;
        var add = contract.Methods.Single(m => m.Name == nameof(INodeV5Counter.Add));
        var start = node.StartAsync(ct);
        await entered.Task.WaitAsync(ct);
        var joined = node.StartAsync(ct);
        var address = (IPEndPoint)first.LocalEndPoint!;
        await using var factory = new SocketClientTransportFactory(address);
        await using var connection = await factory.ConnectAsync(ct);
        var wire = new WirePeer(connection, ct);
        // Queue the complete opening exchange and first Add in the TCP backlog.
        // The successful case checks the route grant and the same request bytes.
        byte[] hello = [.. WireHello(3), 1, 0, 0, 0, 0, 0];
        const long route = 0x1000001;
        try
        {
            await wire.WriteAsync(0, 0, 0, hello);
            await wire.WriteAsync(2, 0, 1, WireView(contract.ContractId, add));
            await wire.QueryAsync(0, 0, 3, []);
            // Hello offers no compression, so neither payload carries a profile byte.
            await wire.WriteAsync(4, 0, 1, [.. I64(route), .. I64(100_000_000), 0, 0, .. I32(41)]);
            Check(node.State == NodeState.Starting && !start.IsCompleted && !joined.IsCompleted &&
                first.Accepts == 0 && activations == 0 && calls == 0, "The first listener opened admission early.");
        }
        finally { release.TrySetResult(); }

        if (fail)
        {
            foreach (var waiter in new[] { start, joined })
                await ExpectAsync<SocketException>(() => waiter, e => ReferenceEquals(e, node.Fault));
            using var rebound = new TcpListener(address);
            rebound.Start();
            await node.DisposeAsync().AsTask().WaitAsync(ct);
            Check(node.State == NodeState.Faulted && first.Disposals == 1 && first.Accepts == 0 &&
                node.RegisteredSessionCount == 0 && activations == 0 && calls == 0 && instance.Released == 0 &&
                service.Revision == 2 && service.LastChange.Retirement.ReferencesReleased,
                "Failed startup accepted a queued call or leaked a listener or service.");
            return;
        }
        await Task.WhenAll(start, joined);
        (await wire.ReadAsync(1, 0, 0)).End(hello);
        (await wire.ReadAsync(3, 0, 1)).End([.. new byte[8], .. MethodBytes(add), .. I64(route)]);
        (await wire.ReadAsync(16, 1, 0)).End([3, 0, 0, 0, 0, 0]);
        (await wire.ReadAsync(5, 0, 1)).End([.. new byte[8], .. I32(42)]);
        Check(node.State == NodeState.Running && first.Accepts > 0 && activations == 1 && calls == 1,
            "The queued call was not dispatched exactly once after publication.");
    }

    [Test]
    public async Task V4RequestMatchesIndependentHeaderAndSurvivesBytewiseFragmentation()
    {
        byte[] bytes = [0x8B, 4, 0, 2, 8, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 1, 0, 0, 0, 0];
        var pipe = new Pipe(new System.IO.Pipelines.PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1));
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var pending = PeerFrame.ReadAsync(pipe.Reader, 8, guard.Token).AsTask();
        foreach (var b in bytes) await pipe.Writer.WriteAsync(new byte[] { b }, guard.Token);
        var decoded = await pending;
        var writer = new ArrayBufferWriter<byte>();
        decoded.Write(writer);
        Check(decoded.Kind == PeerOp.Request && decoded.Id == 1 && decoded.Lane == 2 && writer.WrittenSpan.SequenceEqual(bytes),
            "Independent little-endian wire vector mismatch.");
        await pipe.Writer.CompleteAsync();
        await pipe.Reader.CompleteAsync();
    }
}
