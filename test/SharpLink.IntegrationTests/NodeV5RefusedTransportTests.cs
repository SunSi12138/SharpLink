namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    private sealed class RefusalListener : IServerTransportListener
    {
        internal readonly TaskCompletionSource<ITransportConnection> Incoming =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Resumed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool _first = true;

        public EndPoint? LocalEndPoint => null;

        public async ValueTask<ITransportConnection> AcceptAsync(CancellationToken cancellationToken = default)
        {
            if (_first)
            {
                _first = false;
                return await Incoming.Task.WaitAsync(cancellationToken);
            }
            Resumed.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("Unexpected second accept.");
        }

        public ValueTask DisposeAsync() => default;
    }

    [Test]
    [Arguments(true, false)]
    [Arguments(true, true)]
    [Arguments(false, false)]
    [Arguments(false, true)]
    public async Task RefusedTransportRetainsPhysicalCapacityUntilCleanup(bool handshakeFull, bool cleanupFails)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var pipe = "n5-refusal-" + Guid.NewGuid().ToString("N");
        var first = new RejectedHandshake(false);
        var refused = new RejectedHandshake(cleanupFails);
        var listener = new RefusalListener();
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api").Build();
        await using var node = SharpLinkNode.CreateBuilder()
            .UseLimits(new() { MaxHandshakes = handshakeFull ? 1 : 2, MaxSessions = handshakeFull ? 2 : 1 })
            .Dial("first", () => new SingleConnectionClientFactory(first))
            .Listen("in", _ => ValueTask.FromResult<IServerTransportListener>(listener))
            .DialPipe("healthy", pipe).AllowAnonymous("first", "in", "healthy").Build();
        await Task.WhenAll(server.StartAsync(ct), node.StartAsync(ct));
        var opening = node.OpenSessionAsync("first", ct);
        try
        {
            await first.Entered.Task.WaitAsync(ct);
            listener.Incoming.SetResult(refused);
            await refused.Closing.Task.WaitAsync(ct);
            Check(!refused.Entered.Task.IsCompleted, "A refused transport started negotiating.");
            Check(handshakeFull ? node.AdmissionRejections is { Handshake: 1, Session: 0 }
                : node.AdmissionRejections is { Handshake: 0, Session: 1 }, "Incorrect admission refusal.");

            first.Reject.SetResult();
            await first.Closing.Task.WaitAsync(ct);
            // If the session limit was full, let the original transport finish
            // cleanup. The refused transport now accounts for the only slot.
            if (!handshakeFull)
            {
                first.Release.SetResult();
                await ExpectAsync<IOException>(() => opening.WaitAsync(ct), e => ReferenceEquals(e, first.Rejection));
            }
            await ExpectAsync<SharpLinkException>(async () =>
            {
                await using var unexpected = await node.OpenSessionAsync("healthy", ct);
            }, e => e.Code == SharpLinkErrorCode.ResourceExhausted);
            Check(handshakeFull ? node.AdmissionRejections is { Handshake: 1, Session: 1 }
                : node.AdmissionRejections is { Handshake: 0, Session: 2 }, "Cleanup did not consume physical capacity.");

            refused.Release.SetResult();
            await listener.Resumed.Task.WaitAsync(ct);
            await using var recovered = await node.OpenSessionAsync("healthy", ct);
            Check(recovered.IsActive && refused.Disposals == 1, "Refusal did not release exactly one transport.");
        }
        finally
        {
            first.Reject.TrySetResult();
            first.Release.TrySetResult();
            refused.Release.TrySetResult();
            await ExpectAsync<IOException>(() => opening.WaitAsync(ct), e => ReferenceEquals(e, first.Rejection));
        }
    }
}
