using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed class PeerDeadlineTests
{
    [Test]
    [Arguments(20, 18, 15)]
    [Arguments(45, 30, 40)]
    [Arguments(0, 30, 0)]
    public async Task ReverseCallsUseRemainingParentBudgetOnlyWhenSupplied(
        int parentSeconds, int expectedUnarySeconds, int expectedStreamSeconds)
    {
        // Only the guard observes real time. Each endpoint owns its own monotonic clock.
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var hub = new Hub();
        var listener = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .UseTimeProvider(hub.Clock)
            .AddService<IPeerDeadlineHub>(hub)
            .OnPeerConnected(hub.Ready.CapturePeer);
        var port = ((IPEndPoint)listener.Transport!.LocalEndPoint!).Port;
        await using var server = listener.Build();
        await server.StartAsync(guard.Token);

        var dialer = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port)
            .UseTimeProvider(new ManualTimeProvider())
            .AddService<IPeerDeadlineCallback>(new Callback());
        if (parentSeconds == 0)
            dialer.DisableRequestTimeout();
        else
            dialer.UseRequestTimeout(TimeSpan.FromSeconds(parentSeconds));
        await using var client = dialer.Build();
        await client.ConnectAsync(guard.Token);
        await hub.Ready.Task.WaitAsync(guard.Token);

        var observed = await client.GetProxy<IPeerDeadlineHub>().ProbeAsync().AsTask().WaitAsync(guard.Token);
        // Omitted parent arguments inside the very same handler must still produce
        // the reverse client's 30-second unary fallback and an untimed stream.
        long[] expected = [Ticks(expectedUnarySeconds), Ticks(30), Ticks(expectedStreamSeconds), NoDeadline];
        if (!observed.SequenceEqual(expected))
            throw new InvalidOperationException(
                $"Expected unary with/without parent and stream with/without parent [{string.Join(", ", expected)}] ticks, " +
                $"received [{string.Join(", ", observed)}].");
    }

    [Test]
    [Arguments(true, 12)]
    [Arguments(false, 20)]
    public async Task OptInCapsEachHopWithoutLeakingToOtherPeersOrDetachedWork(
        bool enableDialer, int expectedLastHop)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = guard.Token;
        var hub = new RelayHub();
        var first = new TaskCompletionSource<IPeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource<IPeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var listener = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .UseTimeProvider(hub.Clock).UsePeerDeadlinePropagation()
            .AddService<IPeerDeadlineRelay>(hub)
            .AddService<IPeerDeadlineCallback>(new Callback())
            .OnPeerConnected(peer =>
            {
                if (!first.TrySetResult(peer))
                    second.TrySetResult(peer);
                return ValueTask.CompletedTask;
            });
        var port = ((IPEndPoint)listener.Transport!.LocalEndPoint!).Port;
        await using var server = listener.Build();
        await server.StartAsync(ct);

        var relay = new Callback();
        var dialer = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port)
            .UseTimeProvider(relay.Clock).UseRequestTimeout(TimeSpan.FromSeconds(20))
            .AddService<IPeerDeadlineCallback>(relay);
        if (enableDialer)
            dialer.UsePeerDeadlinePropagation();
        await using var client = dialer.Build();
        await client.ConnectAsync(ct);
        hub.Primary = (await first.Task.WaitAsync(ct)).GetProxy<IPeerDeadlineCallback>();
        relay.ReturnToHub = client.GetProxy<IPeerDeadlineCallback>();

        await using var other = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port)
            .UseTimeProvider(new ManualTimeProvider()).UseRequestTimeout()
            .AddService<IPeerDeadlineCallback>(new Callback()).Build();
        await other.ConnectAsync(ct);
        hub.Other = (await second.Task.WaitAsync(ct)).GetProxy<IPeerDeadlineCallback>();

        long[] budgets;
        try
        {
            budgets = await client.GetProxy<IPeerDeadlineRelay>().RelayAsync().AsTask().WaitAsync(ct);
        }
        finally { hub.AfterReturn.TrySetResult(); }
        long[] expected = [Ticks(8), Ticks(18), Ticks(30), Ticks(15), Ticks(expectedLastHop)];
        if (!budgets.SequenceEqual(expected))
            throw new InvalidOperationException(
                $"Expected [{string.Join(", ", expected)}] ticks, received [{string.Join(", ", budgets)}].");
        if (await hub.Detached!.WaitAsync(ct) != Ticks(30))
            throw new InvalidOperationException("A detached task inherited a completed handler's deadline.");
    }

    [Test]
    [Arguments("worker", "north", 18)]
    [Arguments("worker", "North", 30)]
    [Arguments("Worker", "north", 30)]
    public async Task LogicalCallbackUsesExactAuthenticatedSubjectAndTenant(
        string subject, string tenant, int expectedSeconds)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = guard.Token;
        var hub = new RelayHub();
        var ready = System.Threading.Channels.Channel.CreateUnbounded<IPeerSession>();
        var listener = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .UseTimeProvider(hub.Clock).UsePeerDeadlinePropagation()
            .AddService<IPeerDeadlineRelay>(hub)
            .RequireAuthentication().UseAuthenticator(SharpLinkAuthenticator.CreateServer((request, _) =>
            {
                var identity = request.Payload.Span[0] == 1
                    ? new SharpLinkAuthenticationContext("worker", "north", ["caller"])
                    : new SharpLinkAuthenticationContext(subject, tenant, ["callback"]);
                return ValueTask.FromResult(SharpLinkAuthenticationResult.Authenticate(identity));
            }))
            .OnPeerConnected(ready.Writer.CapturePeer);
        var port = ((IPEndPoint)listener.Transport!.LocalEndPoint!).Port;
        await using var server = listener.Build();
        await server.StartAsync(ct);

        ISharpLinkClient CreateClient(byte id) => SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port)
            .UseTimeProvider(new ManualTimeProvider()).UseRequestTimeout(TimeSpan.FromSeconds(20))
            .UseAuthenticator(SharpLinkAuthenticator.CreateClient(_ =>
                ValueTask.FromResult<ReadOnlyMemory<byte>>(new byte[] { id })))
            .AddService<IPeerDeadlineCallback>(new Callback()).Build();

        await using var first = CreateClient(1);
        await first.ConnectAsync(ct);
        hub.Primary = (await ready.Reader.ReadAsync(ct)).GetProxy<IPeerDeadlineCallback>();
        await using var second = CreateClient(2);
        await second.ConnectAsync(ct);
        await ready.Reader.ReadAsync(ct);
        hub.Other = server.Peers.GetEndpoint(subject, tenant, "callback").GetProxy<IPeerDeadlineCallback>();

        long[] budgets;
        try { budgets = await first.GetProxy<IPeerDeadlineRelay>().RelayAsync().AsTask().WaitAsync(ct); }
        finally { hub.AfterReturn.TrySetResult(); }
        long[] expected = [Ticks(8), Ticks(18), Ticks(expectedSeconds), Ticks(15)];
        if (!budgets.SequenceEqual(expected) || await hub.Detached!.WaitAsync(ct) != Ticks(30))
            throw new InvalidOperationException("A pooled callback inherited the wrong caller's deadline.");
    }

    // No injected context or explicit parent on this root method. This exercises
    // the singleton Unary path that normally omits the context snapshot.
    private sealed class RelayHub : IPeerDeadlineRelay
    {
        internal ManualTimeProvider Clock { get; } = new();
        internal IPeerDeadlineCallback Primary = null!;
        internal IPeerDeadlineCallback Other = null!;
        internal TaskCompletionSource AfterReturn { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task<long>? Detached;

        public async ValueTask<long[]> RelayAsync()
        {
            await Task.Yield();
            Clock.Advance(TimeSpan.FromSeconds(2));
            var shorter = await Primary.UnaryAsync(Parent(8));
            var longer = await Primary.UnaryAsync(Parent(80));
            var other = await Other.UnaryAsync();
            var stream = Primary.StreamAsync();
            Clock.Advance(TimeSpan.FromSeconds(3));
            var results = new List<long> { shorter, longer, other };
            await foreach (var ticks in stream)
                results.Add(ticks);
            Detached = RunAfterReturnAsync();
            return results.ToArray();
        }

        private SharpLinkParentDeadline Parent(int seconds)
            => new(RpcDeadline.Create(TimeSpan.FromSeconds(seconds), Clock), Clock);

        private async Task<long> RunAfterReturnAsync()
        {
            await AfterReturn.Task;
            return await Primary.UnaryAsync();
        }
    }

    private const long NoDeadline = -1;
    private static long Ticks(int seconds) => seconds == 0 ? NoDeadline : TimeSpan.FromSeconds(seconds).Ticks;

    private sealed class Hub : IPeerDeadlineHub
    {
        internal ManualTimeProvider Clock { get; } = new();
        internal TaskCompletionSource<IPeerSession> Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<long[]> ProbeAsync(SharpLinkCallContextValue call = default)
        {
            var peer = await Ready.Task;
            if (peer.SessionId != call.SessionId)
                throw new InvalidOperationException("The callback must use the requesting peer.");
            var callback = peer.GetProxy<IPeerDeadlineCallback>();
            Clock.Advance(TimeSpan.FromSeconds(2));
            var inherited = await callback.UnaryAsync(call.ParentDeadline);
            var independent = await callback.UnaryAsync();

            // Opening an output stream is lazy. Delaying its first read must consume
            // three more seconds of the original budget without starting a new one.
            var stream = callback.StreamAsync(call.ParentDeadline);
            Clock.Advance(TimeSpan.FromSeconds(3));
            var inheritedStream = await ReadOneAsync(stream);
            var independentStream = await ReadOneAsync(callback.StreamAsync());
            return [inherited, independent, inheritedStream, independentStream];
        }

        private static async Task<long> ReadOneAsync(IAsyncEnumerable<long> stream)
        {
            await using var reader = stream.GetAsyncEnumerator();
            if (!await reader.MoveNextAsync())
                throw new InvalidOperationException("The callback did not report its budget.");
            var ticks = reader.Current;
            if (await reader.MoveNextAsync())
                throw new InvalidOperationException("The callback reported more than one budget.");
            return ticks;
        }
    }

    private sealed class Callback : IPeerDeadlineCallback
    {
        internal ManualTimeProvider Clock { get; } = new();
        internal IPeerDeadlineCallback? ReturnToHub;

        public ValueTask<long> UnaryAsync(SharpLinkParentDeadline parent = default, SharpLinkCallContextValue call = default)
            => ValueTask.FromResult(Remaining(parent, call));

        public async IAsyncEnumerable<long> StreamAsync(
            SharpLinkParentDeadline parent = default, SharpLinkCallContextValue call = default)
        {
            await Task.Yield();
            yield return Remaining(parent, call);
            if (ReturnToHub is { } next)
            {
                Clock.Advance(TimeSpan.FromSeconds(3));
                yield return await next.UnaryAsync();
            }
        }

        private static long Remaining(SharpLinkParentDeadline parent, SharpLinkCallContextValue call)
        {
            if (!parent.Equals(default(SharpLinkParentDeadline)) || call.SessionId is null || call.Clock is not { } clock)
                throw new InvalidOperationException("Only the injected callback context may carry the received budget.");
            return call.Deadline.HasValue ? call.Deadline.GetRemaining(clock).Ticks : NoDeadline;
        }
    }
}

[RpcContract]
public interface IPeerDeadlineHub : IService
{
    [NonCancellable]
    ValueTask<long[]> ProbeAsync(SharpLinkCallContextValue call = default);
}

[RpcContract]
public interface IPeerDeadlineCallback : IService
{
    [NonCancellable]
    ValueTask<long> UnaryAsync(SharpLinkParentDeadline parent = default, SharpLinkCallContextValue call = default);

    [NonCancellable]
    IAsyncEnumerable<long> StreamAsync(SharpLinkParentDeadline parent = default, SharpLinkCallContextValue call = default);
}

[RpcContract]
public interface IPeerDeadlineRelay : IService
{
    [NonCancellable]
    ValueTask<long[]> RelayAsync();
}
