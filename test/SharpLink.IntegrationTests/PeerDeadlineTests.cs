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
            .OnPeerConnected(peer => { hub.Ready.TrySetResult(peer); });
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
        public ValueTask<long> UnaryAsync(SharpLinkParentDeadline parent = default, SharpLinkCallContextValue call = default)
            => ValueTask.FromResult(Remaining(parent, call));

        public async IAsyncEnumerable<long> StreamAsync(
            SharpLinkParentDeadline parent = default, SharpLinkCallContextValue call = default)
        {
            await Task.Yield();
            yield return Remaining(parent, call);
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
