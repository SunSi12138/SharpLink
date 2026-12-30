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
}
