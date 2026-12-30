using System.Threading.Tasks.Sources;

namespace SharpLink.IntegrationTests;

public sealed class PeerCallbackLifetimeTests
{
    private static SharpLinkServerBuilder Listener() =>
        SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .UseConnectionAdmission(options =>
            {
                options.MaxConcurrentConnections = 1;
                options.MaxConcurrentHandshakes = 1;
            })
            .AddService<IConnectionBehaviorService>(new ConnectionBehaviorService());

    private static ISharpLinkClient Worker(int port) =>
        SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port).UseRequestTimeout()
            .AddService<IConnectionBehaviorService>(new ConnectionBehaviorService()).Build();

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private static void CheckStopped(SharpLinkServer server)
    {
        var snapshot = server.FrameworkTaskSnapshotForDiagnostics;
        Require(snapshot.IsDrained && snapshot.ActiveTasks == 0 && snapshot.RetainedFailures == 0 &&
            snapshot.LateRegistrations == 0 && snapshot.RejectedRegistrations == 0,
            $"Unexpected framework task accounting after shutdown: {snapshot}.");
        Require(server.ConnectionAdmission.ActiveHandshakes == 0 && server.ConnectionAdmission.ActiveConnections == 0,
            "The peer left a handshake or connection lease behind.");
        Require(server.Peers.ActiveSessionCount == 0, "A stopped peer is still registered.");
    }

    [Test]
    public async Task DisconnectShouldReleaseTheReverseClientBeforeAnApplicationCallbackFinishes()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        var entered = new TaskCompletionSource<IPeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var completion = new LateFailure();
        var builder = Listener().OnPeerConnected(peer =>
        {
            entered.TrySetResult(peer);
            return completion.Notification;
        });
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = (SharpLinkServer)builder.Build();
        await server.StartAsync(ct);
        await using var client = Worker(port);
        try
        {
            await client.ConnectAsync(ct);
            var peer = await entered.Task.WaitAsync(ct);
            Require(server.ConnectionAdmission.ActiveHandshakes == 0 && server.ConnectionAdmission.ActiveConnections == 1,
                "Peer registration must follow handshake release and precede connection release.");
            Require(await peer.GetProxy<IConnectionBehaviorService>().PingAsync(10).AsTask().WaitAsync(ct) == 11,
                "The pending application callback blocked reverse traffic.");

            await client.StopAsync(ct);
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (server.ConnectionAdmission.ActiveConnections != 0 ||
                server.FrameworkTaskSnapshotForDiagnostics.Operations.Any(static task => task.Operation == "ReversePeerClient"))
                await Task.Delay(10, cleanup.Token);
            Require(peer.State == PeerSessionState.Closed && !server.Peers.TryGetSessionById(peer.SessionId, out _),
                "The disconnected peer remained available.");
            await server.StopAsync(TimeSpan.Zero, cleanup.Token);
            CheckStopped(server);
            Require(completion.Consumptions == 0, "Application callback finished before its explicit release.");
        }
        finally
        {
            completion.Fail();
        }
        await completion.Consumed.Task.WaitAsync(ct);
        Require(completion.Consumptions == 1, "The detached ValueTask must be observed exactly once.");
        CheckStopped(server);
    }

    [Test]
    public async Task ConnectedCallbackMayAwaitShutdownWithoutJoiningItself()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        var startStop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SharpLinkServer? listener = null;
        async ValueTask StopFromCallback(IPeerSession peer)
        {
            try
            {
                await startStop.Task.WaitAsync(ct);
                await listener!.StopAsync(TimeSpan.FromSeconds(2), ct);
                Require(peer.State == PeerSessionState.Closed, "Shutdown returned with an active peer.");
                stopped.TrySetResult();
            }
            catch (Exception error) { stopped.TrySetException(error); }
        }
        var builder = Listener().OnPeerConnected(StopFromCallback);
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = (SharpLinkServer)builder.Build();
        listener = server;
        await server.StartAsync(ct);
        await using var client = Worker(port);
        await client.ConnectAsync(ct);
        startStop.TrySetResult();
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(6), ct);
        CheckStopped(server);
    }

    [Test]
    public async Task CallerCancellationShouldNotStrandAnAcceptedGoAway()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        var ready = new TaskCompletionSource<IPeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var builder = Listener().OnPeerConnected(ready.CapturePeer);
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = builder.Build();
        await server.StartAsync(ct);
        await using var client = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port).UseRequestTimeout()
            .AddService<IConnectionBehaviorService>(new ConnectionBehaviorService
            {
                SlowUnaryStarted = started,
                ContinueSlowUnary = release.Task
            }).Build();
        await client.ConnectAsync(ct);
        var peer = await ready.Task.WaitAsync(ct);
        var cancelled = peer.InitiateGoAwayAsync(cancellationToken: new CancellationToken(true)).AsTask();
        try { await cancelled.WaitAsync(ct); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        Require(cancelled.IsCanceled && peer.State == PeerSessionState.Active, "Pre-cancelled GoAway changed admission.");

        var reply = peer.GetProxy<IConnectionBehaviorService>().SlowAsync(37, ct).AsTask();
        try
        {
            await started.Task.WaitAsync(ct);
            using var stopWaiting = new CancellationTokenSource();
            var drain = peer.InitiateGoAwayAsync(cancellationToken: stopWaiting.Token).AsTask();
            Require(peer.State == PeerSessionState.Draining && !drain.IsCompleted, "GoAway bypassed a reverse call.");
            stopWaiting.Cancel();
            try { await drain.WaitAsync(ct); }
            catch (OperationCanceledException) when (stopWaiting.IsCancellationRequested) { }
            Require(drain.IsCanceled, "The caller could not stop waiting for GoAway.");
        }
        finally { release.TrySetResult(); }
        Require(await reply.WaitAsync(ct) == 37, "GoAway truncated the reverse response.");
        // No second GoAway request or server stop should be necessary to finish the first one.
        while (peer.State != PeerSessionState.Closed)
            await Task.Delay(10, ct);
    }

    [Test]
    public async Task IdentityExpiryShouldApplyToCachedProxiesAndExcludeOnlyTheExpiredSession()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        var start = DateTimeOffset.UtcNow.AddDays(1);
        var expires = start.AddMinutes(2);
        var reverseExpires = start.AddMinutes(1);
        var clock = new SharpLink.UnitTests.Runtime.ManualTimeProvider(start);
        var workerClock = new SharpLink.UnitTests.Runtime.ManualTimeProvider(start);
        var first = new TaskCompletionSource<IPeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource<IPeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var builder = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback).UseTimeProvider(clock)
            .AddService<IConnectionBehaviorService>(new ConnectionBehaviorService())
            .RequireAuthentication()
            .UsePeerAuthenticator(SharpLinkAuthenticator.CreateClient(_ =>
                ValueTask.FromResult<ReadOnlyMemory<byte>>(new byte[] { 42 })))
            .UseAuthenticator(SharpLinkAuthenticator.CreateServer((request, _) =>
                ValueTask.FromResult(SharpLinkAuthenticationResult.Authenticate(
                    new SharpLinkAuthenticationContext("worker",
                        expiresAt: request.Payload.Span[0] == 1 ? expires : expires.AddMinutes(2))))))
            .OnPeerConnected(peer =>
            {
                if (!first.TrySetResult(peer))
                    second.TrySetResult(peer);
                return ValueTask.CompletedTask;
            });
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        ISharpLinkClient Dial(byte identity) =>
            SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port).UseRequestTimeout()
                .UseTimeProvider(workerClock)
                .UsePeerAuthenticator(SharpLinkAuthenticator.CreateServer((_, _) =>
                    ValueTask.FromResult(SharpLinkAuthenticationResult.Authenticate(
                        new SharpLinkAuthenticationContext("hub", expiresAt: reverseExpires)))))
                .UseAuthenticator(SharpLinkAuthenticator.CreateClient(_ =>
                    ValueTask.FromResult<ReadOnlyMemory<byte>>(new byte[] { identity })))
                .AddService<IConnectionBehaviorService>(new ConnectionBehaviorService()).Build();
        await using var server = builder.Build();
        await server.StartAsync(ct);
        await using var one = Dial(1);
        await one.ConnectAsync(ct);
        var expiring = await first.Task.WaitAsync(ct);
        var cached = expiring.GetProxy<IConnectionBehaviorService>();
        Require(await cached.PingAsync(1).AsTask().WaitAsync(ct) == 2, "Initial peer call failed.");
        await using var two = Dial(2);
        await two.ConnectAsync(ct);
        var valid = await second.Task.WaitAsync(ct);
        Require(server.Peers.GetSessions("worker").Count == 2, "Both sessions should initially be active.");

        var forward = one.GetProxy<IConnectionBehaviorService>();
        clock.SetUtcNow(expires.AddTicks(-1));
        Require(await forward.PingAsync(2).AsTask().WaitAsync(ct) == 3 && server.GetVersionPeers().Count == 2,
            "A forward credential is valid until its exact expiration.");

        clock.SetUtcNow(expires);
        await ExpectExpiredAsync(() => forward.PingAsync(2).AsTask(), ct);
        await using var expiredDial = Dial(1);
        await ExpectExpiredAsync(() => expiredDial.ConnectAsync(ct).AsTask(), ct);
        Require(server.GetVersionPeers().Count == 1, "Version selection kept an expired credential.");
        await ExpectExpiredAsync(async () => { _ = await cached.PingAsync(2); }, ct);
        await ExpectExpiredAsync(() =>
        {
            _ = expiring.GetProxy<IConnectionBehaviorService>();
            return Task.CompletedTask;
        }, ct);
        await ExpectExpiredAsync(() => ((IRawPeerSession)expiring)
            .InvokeRawAsync(RpcRouteId.Pack(1, 1), default, cancellationToken: ct).AsTask(), ct);
        Require(!server.Peers.TryGetSessionById(expiring.SessionId, out _) &&
            server.Peers.TryGetSession("worker", out var chosen) && ReferenceEquals(chosen, valid) &&
            server.Peers.ActiveSessionCount == 1 && server.Peers.ActivePeerCount == 1,
            "The registry selected an expired identity or discarded its live sibling.");
        var callback = valid.GetProxy<IConnectionBehaviorService>();
        Require(await callback.PingAsync(3).AsTask().WaitAsync(ct) == 4,
            "The listener clock must not expire the dialer's reverse credential.");
        workerClock.SetUtcNow(reverseExpires);
        await ExpectExpiredAsync(() => callback.PingAsync(3).AsTask(), ct);
        Require(await two.GetProxy<IConnectionBehaviorService>().PingAsync(4).AsTask().WaitAsync(ct) == 5 &&
            valid.State == PeerSessionState.Active, "Reverse expiry affected the forward identity.");
    }

    private static async Task ExpectExpiredAsync(Func<Task> action, CancellationToken ct)
    {
        try { await action().WaitAsync(ct); }
        catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.AuthenticationExpired) { return; }
        throw new InvalidOperationException("A new operation used expired credentials.");
    }

    // An application may return a pooled, single-consumer ValueTask that faults after disconnect.
    private sealed class LateFailure : IValueTaskSource
    {
        private ManualResetValueTaskSourceCore<bool> _source = new() { RunContinuationsAsynchronously = true };
        private int _consumptions;
        internal int Consumptions => Volatile.Read(ref _consumptions);
        internal TaskCompletionSource Consumed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal ValueTask Notification => new(this, _source.Version);
        internal void Fail() => _source.SetException(new InvalidOperationException("Late peer notification failure."));

        public ValueTaskSourceStatus GetStatus(short token) => _source.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => _source.OnCompleted(continuation, state, token, flags);

        public void GetResult(short token)
        {
            Interlocked.Increment(ref _consumptions);
            try { _source.GetResult(token); }
            finally { Consumed.TrySetResult(); }
        }
    }
}
