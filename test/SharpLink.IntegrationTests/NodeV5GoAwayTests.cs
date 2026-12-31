namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    public async Task GoAwayCancellationBeforeAndAfterCommitPreservesTheAdmissionBoundary()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var counter = new Counter(10)
        {
            Nested = async (value, token) =>
            {
                started.TrySetResult();
                await release.Task.WaitAsync(token);
                return value;
            }
        };
        await using var server = SharpLinkNode.CreateBuilder().ListenTcp("tcp", IPAddress.Loopback, 0)
            .AllowAnonymous("tcp").Build();
        await using var service = await server.CreateServiceAsync<INodeV5Counter>(counter, Expose.On("tcp"), ct);
        await server.StartAsync(ct);
        var port = ((IPEndPoint)server.GetLocalEndPoint("tcp")!).Port;
        await using var client = SharpLinkNode.CreateBuilder().DialTcp("server", "127.0.0.1", port)
            .AllowAnonymous("server").Build();
        await client.StartAsync(ct);
        await using var session = await client.OpenSessionAsync("server", ct);
        IPeerSession shared = session;
        var cancelled = new CancellationToken(canceled: true);
        await ExpectAsync<OperationCanceledException>(() => session.InitiateGoAwayAsync(cancelled).AsTask(),
            e => e.CancellationToken == cancelled);
        await ExpectAsync<OperationCanceledException>(() => shared.InitiateGoAwayAsync(cancellationToken: cancelled).AsTask(),
            e => e.CancellationToken == cancelled);
        await ExpectAsync<ArgumentOutOfRangeException>(() => shared.InitiateGoAwayAsync(SharpLinkErrorCode.Unknown).AsTask(),
            e => e.ParamName == "reason");
        await ExpectAsync<NotSupportedException>(() => shared.InitiateGoAwayAsync(SharpLinkErrorCode.Aborted).AsTask(), _ => true);
        await ExpectAsync<NotSupportedException>(() => shared.InitiateGoAwayAsync(message: "maintenance").AsTask(), _ => true);
        Check(session.IsActive, "A cancelled or unsupported request committed a drain.");

        var proxy = session.GetProxy<INodeV5Counter>();
        var call = proxy.Add(32, ct).AsTask();
        Task join;
        try
        {
            await started.Task.WaitAsync(ct);
            using var waiter = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var drain = session.InitiateGoAwayAsync(waiter.Token).AsTask();
            Check(session.State == PeerSessionState.Draining && !drain.IsCompleted, "The call was not retained.");
            waiter.Cancel();
            await ExpectAsync<OperationCanceledException>(() => drain, e => e.CancellationToken == waiter.Token);
            await ExpectAsync<SharpLinkException>(() => proxy.Add(1, ct).AsTask(), e => e.Code == SharpLinkErrorCode.Unavailable);
            join = shared.InitiateGoAwayAsync(cancellationToken: ct).AsTask();
            Check(session.State == PeerSessionState.Draining && !join.IsCompleted, "Cancelling a waiter undid the drain.");
        }
        finally { release.TrySetResult(); }
        Check(await call.WaitAsync(ct) == 42, "GoAway dropped an admitted response.");
        await join.WaitAsync(ct);
        await session.Completion.WaitAsync(ct);
        Check(session.State == PeerSessionState.Closed, "Drained session remained open.");
    }
}
