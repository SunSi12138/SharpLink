namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task InitiatorOwnsControlTimerDisposalAfterSessionDetaches(bool promote)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        using var release = new ManualResetEventSlim();
        var disposing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var returned = 0;
        var clock = new RetryCancellationClock();
        var wire = new RecoveryWire();
        var verifier = SharpLinkAuthenticator.CreateServer((_, _) => ValueTask.FromResult(
            SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("peer"))));
        RpcRollout? approved = null;
        await using var server = SharpLinkNode.CreateBuilder()
            .Listen("api", _ => ValueTask.FromResult<IServerTransportListener>(wire))
            .Authenticate("api", verifier)
            .AllowCoordinatedPromotion("api", (_, _, _) => ValueTask.FromResult(approved))
            .OnPeerConnected(peer => { wire.Accepted.Writer.TryWrite(peer); return default; }).Build();
        await using var client = SharpLinkNode.CreateBuilder().Dial("hub", () => new RecoveryDialer(wire))
            .Authenticate("hub", verifier).ConfigureRuntime(b => b.UseTimeProvider(clock)).Build();
        await using var service = await server.CreateServiceAsync<INodeV5Counter>(new Counter(1), Expose.On("api"), ct);
        await using var callback = await client.CreateServiceAsync<INodeV5Counter>(new Counter(2), Expose.On("hub"), ct);
        approved = await service.StageServiceAsync(new Counter(11), cancellationToken: ct);
        var local = await callback.StageServiceAsync(new Counter(22), cancellationToken: ct);
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        await using var outgoing = await client.OpenSessionAsync("hub", ct);
        var incoming = await wire.Accepted.Reader.ReadAsync(ct);

        // The first deadline belongs to the outer promotion or to the sole
        // preference exchange. No admission, bind or business call is involved.
        clock.OnDispose = () =>
        {
            disposing.TrySetResult();
            release.Wait(ct);
            Interlocked.Increment(ref returned);
        };
        var operation = Task.Run(async () =>
        {
            if (promote)
                Check((await outgoing.PromoteTogetherAsync(local, ct)).PeerReady, "Lost the confirmed promotion.");
            else
                Check(await outgoing.SetResponseCompressionAsync(false, ct) == 1, "Lost the acknowledged revision.");
        });
        try
        {
            await Task.WhenAny(operation, disposing.Task).WaitAsync(ct);
            if (operation.IsCompleted) await operation;
            Check(disposing.Task.IsCompleted && !operation.IsCompleted, "Did not hold the selected control timer.");
            await incoming.DisposeAsync().AsTask().WaitAsync(ct);
            await outgoing.Completion.WaitAsync(ct);
            await client.StopAsync(TimeSpan.Zero, ct);
            var shutdown = client.DisposeAsync().AsTask();
            Check(client.RegisteredSessionCount == 0 && !client.ProducersDrained.IsCompleted &&
                !shutdown.IsCompleted && EndpointLeases(client.RuntimeContext) == 1,
                "Session detachment released the node while a control timer was disposing.");
            release.Set();
            await shutdown.WaitAsync(ct);
        }
        finally
        {
            release.Set();
            await operation.WaitAsync(ct);
        }
        Check(Volatile.Read(ref returned) == 1 && client.ProducersDrained.IsCompletedSuccessfully &&
            EndpointLeases(client.RuntimeContext) == 0, "The control timer did not release the node exactly once.");
    }
}
