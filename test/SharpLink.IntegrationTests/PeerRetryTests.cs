using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed class PeerRetryTests
{
    [Test]
    [Arguments(1)]
    [Arguments(2)]
    [Arguments(3)]
    public async Task SharedRuntimeKeepsReverseRetriesIndependentAndRestrictedToIdempotentUnary(int attempts)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = guard.Token;
        using var runtime = new SharpLinkRuntimeContextBuilder().Build();
        var ready = new TaskCompletionSource<IPeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var hub = new Probe(1);
        var worker = new Probe(2);
        var listener = SharpLinkServerBuilder.Create().UseRuntimeContext(runtime)
            .AddService<IPeerRetryProbe>(hub).OnPeerConnected(peer => { ready.TrySetResult(peer); });
        if (attempts == 3)
            listener.UsePeerRetry();
        if (attempts == 2)
        {
            SharpLinkRetryOptions? retained = null;
            listener.UsePeerRetry(options =>
            {
                options.MaxAttempts = 2;
                options.InitialBackoff = TimeSpan.Zero;
                retained = options;
            });
            retained!.MaxAttempts = 1;
            listener.UsePeerRetry(configure: null); // Preserve the validated two-attempt snapshot.
        }
        listener.UseTcp(0, IPAddress.Loopback);
        var port = ((IPEndPoint)listener.Transport!.LocalEndPoint!).Port;
        await using var server = listener.Build();
        await server.StartAsync(ct);
        var dialer = SharpLinkClientBuilder.Create().UseRuntimeContext(runtime)
            .UseTcp("127.0.0.1", port).UseRequestTimeout().AddService<IPeerRetryProbe>(worker);
        if (attempts == 1)
            dialer.UseRetry(options => options.InitialBackoff = TimeSpan.Zero);
        await using var client = dialer.Build();
        await client.ConnectAsync(ct);
        var peer = await ready.Task.WaitAsync(ct);
        var pair = await PeerFlowPair.CaptureAsync(client, peer, ct);
        var reverse = peer.GetProxy<IPeerRetryProbe>();
        var forward = client.GetProxy<IPeerRetryProbe>();

        await ExpectError(reverse.ReadAsync(10, ct).AsTask(), SharpLinkErrorCode.Unavailable, ct);
        await ExpectError(forward.ReadAsync(10, ct).AsTask(), SharpLinkErrorCode.Unavailable, ct);
        Require(worker.Reads == attempts && hub.Reads == (attempts == 1 ? 3 : 1));
        await ExpectError(reverse.WriteAsync(ct).AsTask(), SharpLinkErrorCode.Unavailable, ct);
        await using (var stream = reverse.WatchAsync(ct).GetAsyncEnumerator())
        {
            Require(await stream.MoveNextAsync() && stream.Current == 2);
            await ExpectError(stream.MoveNextAsync().AsTask(), SharpLinkErrorCode.Unavailable, ct);
        }
        await reverse.NotifyAsync();
        await worker.Notified.Task.WaitAsync(ct);
        while (!pair.Forward.Clean || !pair.Reverse.Clean)
            await Task.Delay(1, ct);
        Require(worker.Writes == 1 && worker.Streams == 1 && worker.Notices == 1);
        Require(peer.State == PeerSessionState.Active && server.Peers.ActiveSessionCount == 1);
    }

    [Test]
    [Arguments("success")]
    [Arguments("deadline")]
    [Arguments("cancel")]
    [Arguments("expired")]
    public async Task RetryKeepsTheSelectedSessionAndOriginalBudgetDuringBackoff(string outcome)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = guard.Token;
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var expiresAt = clock.GetUtcNow().AddMinutes(5);
        var backoff = TimeSpan.FromMilliseconds(1234);
        var budget = outcome == "deadline" ? backoff : TimeSpan.FromSeconds(7);
        var listener = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .UseTimeProvider(clock).AddService<IPeerRetryProbe>(new Probe(0))
            .RequireAuthentication()
            .UseAuthenticator(SharpLinkAuthenticator.CreateServer((request, _) =>
                ValueTask.FromResult(SharpLinkAuthenticationResult.Authenticate(
                    new SharpLinkAuthenticationContext(request.Payload.Span[0] == 3 ? "other" : "worker",
                        expiresAt: expiresAt)))))
            .UsePeerRetry(options =>
            {
                options.MaxAttempts = 2;
                options.InitialBackoff = options.MaxBackoff = backoff;
                options.JitterRatio = 0;
            });
        var port = ((IPEndPoint)listener.Transport!.LocalEndPoint!).Port;
        await using var server = listener.Build();
        await server.StartAsync(ct);

        var first = new Probe(1);
        var sibling = new Probe(2);
        var other = new Probe(3);
        await using var primary = Dialer(first);
        await using var second = Dialer(sibling);
        await using var unrelated = Dialer(other);
        await primary.ConnectAsync(ct);
        while (server.Peers.ActiveSessionCount != 1)
            await Task.Delay(1, ct);
        var pair = await PeerFlowPair.CaptureAsync(primary, server.Peers.GetSessions("worker").Single(), ct);
        await second.ConnectAsync(ct);
        await unrelated.ConnectAsync(ct);
        while (server.Peers.ActiveSessionCount != 3)
            await Task.Delay(1, ct);
        var proxy = server.Peers.GetEndpoint("worker").GetProxy<IPeerRetryProbe>();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var deadline = new SharpLinkParentDeadline(RpcDeadline.Create(budget, clock), clock);
        Require(!clock.HasActiveTimerAt(backoff.Ticks));
        var read = proxy.ReadAsync(1, caller.Token, deadline).AsTask();
        // In the deadline case the first attempt and the backoff share a due
        // time. Wait for the attempt to retire before advancing the clock.
        while (!read.IsCompleted && (!clock.HasActiveTimerAt(backoff.Ticks) ||
            Volatile.Read(ref first.Reads) == 0 || pair.Reverse.Client.PendingCalls.Count != 0 ||
            pair.Reverse.Server.ActiveCalls != 0))
            await Task.Delay(1, ct);
        Require(!read.IsCompleted && first.Reads == 1 && sibling.Reads == 0 && other.Reads == 0);
        Require(first.Remaining == budget.Ticks);
        switch (outcome)
        {
            case "success":
                clock.Advance(backoff);
                Require(await read.WaitAsync(ct) == first.Id && first.Reads == 2);
                Require(first.Remaining == (budget - backoff).Ticks);
                break;
            case "deadline":
                // The deadline wins a tie with the requested retry delay.
                clock.Advance(budget);
                await ExpectError(read, SharpLinkErrorCode.DeadlineExceeded, ct);
                break;
            case "cancel":
                caller.Cancel();
                try { await read.WaitAsync(ct); throw new InvalidOperationException("Expected cancellation."); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
                break;
            case "expired":
                clock.SetUtcNow(expiresAt);
                clock.Advance(backoff);
                await ExpectError(read, SharpLinkErrorCode.AuthenticationExpired, ct);
                break;
        }
        Require(first.Reads == (outcome == "success" ? 2 : 1) && sibling.Reads == 0 && other.Reads == 0);

        ISharpLinkClient Dialer(Probe probe) => SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port)
            .UseTimeProvider(new ManualTimeProvider()).UseRequestTimeout()
            .UseAuthenticator(SharpLinkAuthenticator.CreateClient(_ =>
                ValueTask.FromResult<ReadOnlyMemory<byte>>(new byte[] { (byte)probe.Id })))
            .AddService<IPeerRetryProbe>(probe).Build();
    }

    [Test]
    public void InvalidRetrySettingsFailBeforeAnyConnection()
    {
        var client = SharpLinkClientBuilder.Create().UseRetry(null);
        try
        {
            client.UseRetryPolicy(null!);
            throw new InvalidOperationException("A null custom policy was accepted.");
        }
        catch (ArgumentNullException error) when (error.ParamName == "policy") { }

        var listener = SharpLinkServerBuilder.Create().UsePeerRetry(null);
        try { listener.UsePeerRetry(options => options.MaxAttempts = 11); }
        catch (ArgumentOutOfRangeException) { return; }
        throw new InvalidOperationException("An unbounded retry policy was accepted.");
    }

    private static async Task ExpectError(Task operation, SharpLinkErrorCode code, CancellationToken ct)
    {
        try { await operation.WaitAsync(ct); }
        catch (SharpLinkException error) when (error.Code == code) { return; }
        throw new InvalidOperationException($"Expected {code}.");
    }

    private static void Require(bool condition, [CallerArgumentExpression(nameof(condition))] string? expression = null)
    {
        if (!condition)
            throw new InvalidOperationException(expression);
    }

    private sealed class Probe(int id) : IPeerRetryProbe
    {
        internal int Id => id;
        internal int Reads;
        internal int Writes;
        internal int Streams;
        internal int Notices;
        internal long Remaining;
        internal readonly TaskCompletionSource Notified = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask<int> ReadAsync(int failures, CancellationToken ct,
            SharpLinkParentDeadline parent = default, SharpLinkCallContextValue call = default)
        {
            Remaining = call.Deadline.GetRemaining(call.Clock!).Ticks;
            if (Interlocked.Increment(ref Reads) <= failures)
                throw TemporaryFailure();
            return ValueTask.FromResult(id);
        }

        public ValueTask<int> WriteAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref Writes);
            throw TemporaryFailure();
        }

        public async IAsyncEnumerable<int> WatchAsync([EnumeratorCancellation] CancellationToken ct)
        {
            Interlocked.Increment(ref Streams);
            await Task.Yield();
            yield return id;
            throw TemporaryFailure();
        }

        public ValueTask NotifyAsync()
        {
            Interlocked.Increment(ref Notices);
            Notified.TrySetResult();
            throw TemporaryFailure();
        }

        private static SharpLinkException TemporaryFailure() => new(SharpLinkErrorCode.Unavailable, "Try later.");
    }
}

[RpcContract]
public interface IPeerRetryProbe : IService
{
    [Idempotent]
    ValueTask<int> ReadAsync(int failures, CancellationToken ct,
        SharpLinkParentDeadline parent = default, SharpLinkCallContextValue call = default);
    ValueTask<int> WriteAsync(CancellationToken ct);
    IAsyncEnumerable<int> WatchAsync(CancellationToken ct);
    [Oneway, NonCancellable]
    ValueTask NotifyAsync();
}
