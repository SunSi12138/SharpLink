using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public partial class IntegrationBehaviorTests
{
    [Test]
    public async Task FinishingTheReverseHandshakeDuringStopPreservesAnAcceptedForwardCall()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = timeout.Token;
        var authenticating = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var authenticate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var notifications = 0;
        var hub = new ConnectionBehaviorService
        {
            SlowUnaryStarted = new(TaskCreationOptions.RunContinuationsAsynchronously),
            ContinueSlowUnary = release.Task
        };
        var builder = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .AddService<IConnectionBehaviorService>(hub)
            .UsePeerAuthenticator(SharpLinkAuthenticator.CreateClient(_ =>
                ValueTask.FromResult<ReadOnlyMemory<byte>>(new byte[] { 7 })))
            .OnPeerConnected(_ =>
            {
                Interlocked.Increment(ref notifications);
                return ValueTask.CompletedTask;
            });
        int port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = (SharpLinkServer)builder.Build();
        await server.StartAsync(ct);
        await using var client = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port)
            .UseRequestTimeout().RequireContract<IConnectionBehaviorService>()
            .AddService<IConnectionBehaviorService>(new ConnectionBehaviorService())
            .UsePeerAuthenticator(SharpLinkAuthenticator.CreateServer(async (_, cancellation) =>
            {
                authenticating.TrySetResult();
                await authenticate.Task.WaitAsync(cancellation);
                return SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("listener"));
            })).Build();
        try
        {
            await client.ConnectAsync(ct);
            var connection = ReadCreditTestField<ClientConnection[]>(client, "_readyConnections").Single();
            var reverse = connection.Session.PeerTransport!;
            await authenticating.Task.WaitAsync(ct);
            var forward = client.GetProxy<IConnectionBehaviorService>().SlowAsync(71, ct).AsTask();
            await hub.SlowUnaryStarted!.Task.WaitAsync(ct);
            var stop = server.StopAsync(TimeSpan.FromSeconds(10), ct).AsTask();
            // The ordinary GoAway has reached the original dialer, whose in-flight
            // call still owns the physical connection. No reverse peer was admitted.
            await reverse.GoAwayReceived.WaitAsync(ct);
            authenticate.TrySetResult();
            // BindRetirement follows the successful reverse handshake and the
            // manifest flush. Keep the call open while the listener processes it.
            var bound = ReadCreditTestField<TaskCompletionSource<Func<CancellationToken, Task>>>(reverse, "_drainServer");
            await bound.Task.WaitAsync(ct);
            await Task.WhenAny(forward, Task.Delay(TimeSpan.FromSeconds(1), ct));
            release.TrySetResult();
            Ensure(await forward.WaitAsync(ct) == 71, "the accepted forward response must survive the reverse handshake");
            await stop.WaitAsync(ct);
            Ensure(Volatile.Read(ref notifications) == 0 && server.Peers.ActiveSessionCount == 0,
                "draining must suppress the late peer notification");
            var snapshot = server.FrameworkTaskSnapshotForDiagnostics;
            Ensure(snapshot.IsDrained && snapshot.ActiveTasks == 0 && snapshot.RetainedFailures == 0,
                $"late handshake left framework tasks after stop: {snapshot}");
        }
        finally
        {
            authenticate.TrySetResult();
            release.TrySetResult();
        }
    }

    [Test]
    public async Task ForwardIdentityExpiryDuringReverseHandshakePreservesAnAcceptedForwardCall()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = timeout.Token;
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow.AddDays(1));
        var expires = clock.GetUtcNow().AddMinutes(1);
        var authenticating = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var authenticate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var notifications = 0;
        var hub = new ConnectionBehaviorService
        {
            SlowUnaryStarted = new(TaskCreationOptions.RunContinuationsAsynchronously),
            ContinueSlowUnary = release.Task,
            ContinueSlowRange = release.Task
        };
        var builder = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback).UseTimeProvider(clock)
            .AddService<IConnectionBehaviorService>(hub)
            .RequireAuthentication()
            .UseAuthenticator(SharpLinkAuthenticator.CreateServer((_, _) =>
                ValueTask.FromResult(SharpLinkAuthenticationResult.Authenticate(
                    new SharpLinkAuthenticationContext("worker", expiresAt: expires)))))
            .UsePeerAuthenticator(SharpLinkAuthenticator.CreateClient(_ =>
                ValueTask.FromResult<ReadOnlyMemory<byte>>(new byte[] { 7 })))
            .OnPeerConnected(_ =>
            {
                Interlocked.Increment(ref notifications);
                return ValueTask.CompletedTask;
            });
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = (SharpLinkServer)builder.Build();
        await server.StartAsync(ct);
        await using var client = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port)
            .UseRequestTimeout().RequireContract<IConnectionBehaviorService>()
            .AddService<IConnectionBehaviorService>(new ConnectionBehaviorService())
            .UseAuthenticator(SharpLinkAuthenticator.CreateClient(_ =>
                ValueTask.FromResult<ReadOnlyMemory<byte>>(new byte[] { 1 })))
            .UsePeerAuthenticator(SharpLinkAuthenticator.CreateServer(async (_, cancellation) =>
            {
                authenticating.TrySetResult();
                await authenticate.Task.WaitAsync(cancellation);
                return SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("listener"));
            })).Build();
        try
        {
            await client.ConnectAsync(ct);
            await authenticating.Task.WaitAsync(ct);
            var dialer = ReadCreditTestField<ClientConnection[]>(client, "_readyConnections").Single();
            var reverse = dialer.Session.PeerTransport!;
            var physical = ServerRegistryTestAccessor.ActiveConnections(server).Values.Single();
            var proxy = client.GetProxy<IConnectionBehaviorService>();
            await using var stream = proxy.SlowRangeAsync(2, 0, ct).GetAsyncEnumerator(ct);
            Ensure(await stream.MoveNextAsync() && stream.Current == 0, "first forward item");
            var forward = proxy.SlowAsync(71, ct).AsTask();
            await hub.SlowUnaryStarted!.Task.WaitAsync(ct);
            Ensure(physical.PeerSession is null && physical.ActiveCalls == 2 && !forward.IsCompleted,
                "both forward handlers must start before reverse authentication completes");

            // Move only the listener's UTC clock. Handshake and call deadlines stay unchanged.
            clock.SetUtcNow(expires);
            authenticate.TrySetResult();
            // PeerSession is assigned before registration. Wait for the listener to finish
            // that decision and own the GoAway reply, or observe premature disconnection.
            while (physical.Session.IsConnected && (physical.PeerSession is null ||
                   !server.FrameworkTaskSnapshotForDiagnostics.Operations.Any(
                       static task => task.Operation == "PeerRetirement")))
            {
                ct.ThrowIfCancellationRequested();
                await Task.Yield();
            }
            release.TrySetResult();
            Ensure(await forward.WaitAsync(ct) == 71, "expiry interrupted an accepted forward response");
            Ensure(await stream.MoveNextAsync() && stream.Current == 1 && !await stream.MoveNextAsync(),
                "expiry interrupted an accepted forward stream");
            Ensure(physical.PeerSession?.State == PeerSessionState.Draining &&
                   server.Peers.ActiveSessionCount == 0 && Volatile.Read(ref notifications) == 0,
                "the expired peer must stay unpublished");
            await EnsureThrowsSharpLinkFast(proxy.PingAsync(2).AsTask(), "next forward call",
                SharpLinkErrorCode.AuthenticationExpired);
            Ensure(physical.Session.IsConnected && dialer.Session.IsConnected &&
                   ReferenceEquals(dialer, ReadCreditTestField<ClientConnection[]>(client, "_readyConnections").Single()),
                "the expired request must be rejected on the original connection");

            await client.StopPeerGracefullyAsync(TimeSpan.FromSeconds(5), ct);
            await server.StopAsync(TimeSpan.Zero, ct);
            Ensure(reverse.GoAwayReceived.IsCompletedSuccessfully &&
                   Volatile.Read(ref notifications) == 0 && server.Peers.ActiveSessionCount == 0 &&
                   server.FrameworkTaskSnapshotForDiagnostics is { IsDrained: true, RetainedFailures: 0 },
                "the expired peer must acknowledge shutdown without notification or retained work");
        }
        finally
        {
            authenticate.TrySetResult();
            release.TrySetResult();
        }
    }
}
