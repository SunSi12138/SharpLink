namespace SharpLink.IntegrationTests;

public sealed class PeerOneWayInputFailureTests
{
    [Test]
    [Arguments(false, true)]
    [Arguments(false, false)]
    [Arguments(true, true)]
    [Arguments(true, false)]
    public async Task FailedOneWayInputStopsItsSiblingBeforeWriterExit(bool reverse, bool failLeft)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = guard.Token;
        var ready = new TaskCompletionSource<IPeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var endpoint = new Endpoint();
        var listener = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .UsePeerInboundConcurrency(1).AddService<IPeerOneWayInputs>(endpoint)
            .OnPeerConnected(peer => { ready.TrySetResult(peer); });
        var port = ((IPEndPoint)listener.Transport!.LocalEndPoint!).Port;
        await using var server = listener.Build();
        await server.StartAsync(ct);
        await using var client = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port)
            .DisableRequestTimeout().UsePeerInboundConcurrency(1).AddService<IPeerOneWayInputs>(endpoint).Build();
        await client.ConnectAsync(ct);
        var peer = await ready.Task.WaitAsync(ct);
        var pair = await PeerFlowPair.CaptureAsync(client, peer, ct);
        var direction = reverse ? pair.Reverse : pair.Forward;
        var owner = Owner(direction.Client);
        var proxy = reverse ? peer.GetProxy<IPeerOneWayInputs>() : client.GetProxy<IPeerOneWayInputs>();

        // The caller token is only for cleanup if the sibling never wakes up.
        using var stop = new CancellationTokenSource();
        var failure = new InvalidOperationException("named OneWay input failed");
        var waiting = Signal();
        var disposing = Signal();
        var release = Signal();
        var left = failLeft ? Faulting() : Blocked();
        var right = failLeft ? Blocked() : Faulting();
        var pending = proxy.NotifyAsync(failLeft, left, right, stop.Token).AsTask();
        try
        {
            await disposing.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            // Local arbitration precedes the join. The writer still owns the wire
            // tails and its physical lease while the sibling finishes disposal.
            await direction.Client.Session.FlushSendQueueAsync(ct);
            if (pending.IsCompleted || endpoint.End.Task.IsCompleted || direction.Client.PendingCalls.Count != 0 ||
                direction.Client.PendingCalls.ActiveInputProducerCount != 1 ||
                !owner.FrameworkTaskSnapshotForDiagnostics.Operations.Any(x => x.Operation == "OneWayStreamingProducer"))
                throw new InvalidOperationException("OneWay lost the pending result, producer or physical input lifetime.");

            release.TrySetResult();
            try
            {
                await pending.WaitAsync(ct);
                throw new InvalidOperationException("A failed OneWay writer returned success.");
            }
            catch (InvalidOperationException error) when (ReferenceEquals(error, failure)) { }

            if (await endpoint.End.Task.WaitAsync(ct) is not SharpLinkException { Code: SharpLinkErrorCode.Cancelled })
                throw new InvalidOperationException("The sibling did not receive its OneWay error tail.");
            while (!direction.Clean ||
                owner.FrameworkTaskSnapshotForDiagnostics.Operations.Any(x => x.Operation == "OneWayStreamingProducer"))
                await Task.Delay(1, ct);
            if (peer.State != PeerSessionState.Active || await proxy.PingAsync(ct) != 42)
                throw new InvalidOperationException("The original Peer did not recover its only inbound slot.");
        }
        finally
        {
            release.TrySetResult();
            stop.Cancel();
            await pending.WaitAsync(ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        async IAsyncEnumerable<int> Faulting()
        {
            yield return 1;
            await waiting.Task.WaitAsync(ct);
            await endpoint.Read.Task.WaitAsync(ct);
            throw failure;
        }

        async IAsyncEnumerable<int> Blocked([EnumeratorCancellation] CancellationToken token = default)
        {
            try
            {
                yield return 2;
                var delay = Task.Delay(Timeout.InfiniteTimeSpan, token);
                waiting.TrySetResult();
                await delay;
            }
            finally
            {
                if (token.IsCancellationRequested)
                    disposing.TrySetResult();
                await release.Task.WaitAsync(ct);
            }
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_client")]
    private static extern ref SharpLinkClient Owner(ClientConnection connection);

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class Endpoint : IPeerOneWayInputs
    {
        internal readonly TaskCompletionSource Read = Signal();
        internal readonly TaskCompletionSource<Exception?> End = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask<int> PingAsync(CancellationToken ct) => ValueTask.FromResult(42);

        public async ValueTask NotifyAsync(bool failLeft, IAsyncEnumerable<int> left,
            IAsyncEnumerable<int> right, CancellationToken ct)
        {
            try
            {
                // The handler never observes the failing stream's terminal.
                await foreach (var item in (failLeft ? right : left).WithCancellation(ct))
                    if (item == 2)
                        Read.TrySetResult();
                End.TrySetResult(null);
            }
            catch (Exception error) { End.TrySetResult(error); }
        }
    }
}

[RpcContract]
public interface IPeerOneWayInputs : IService
{
    ValueTask<int> PingAsync(CancellationToken ct);

    [Oneway]
    ValueTask NotifyAsync(bool failLeft, IAsyncEnumerable<int> left, IAsyncEnumerable<int> right, CancellationToken ct);
}
