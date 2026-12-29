namespace SharpLink.IntegrationTests;

public sealed class PeerCancellationReentryTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RemoteCancelAllowsSynchronousPeerCallbackAndUnrelatedTraffic(bool reverse)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = guard.Token;
        var ready = new TaskCompletionSource<IPeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var hub = new Endpoint(1, ct);
        var worker = new Endpoint(2, ct);
        var listener = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .AddService<IPeerCancellation>(hub)
            .OnPeerConnected(peer => { ready.TrySetResult(peer); });
        var port = ((IPEndPoint)listener.Transport!.LocalEndPoint!).Port;
        await using var server = listener.Build();
        await server.StartAsync(ct);
        await using var client = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port)
            .UseRequestTimeout().AddService<IPeerCancellation>(worker).Build();
        await client.ConnectAsync(ct);
        var peer = await ready.Task.WaitAsync(ct);
        var pair = await PeerFlowPair.CaptureAsync(client, peer, ct);
        var toHub = worker.Other = client.GetProxy<IPeerCancellation>();
        var toWorker = hub.Other = peer.GetProxy<IPeerCancellation>();
        var target = reverse ? worker : hub;
        var receiver = (reverse ? pair.Reverse : pair.Forward).Server;
        using var caller = new CancellationTokenSource();
        await CheckBothDirections();
        var pending = (reverse ? toWorker : toHub).WaitAsync(caller.Token).AsTask();
        try
        {
            await target.Registered.Task.WaitAsync(ct);
            var request = receiver.LastAcceptedRequestId;
            if (!receiver.CallCancellations.TryGetValue(request, out var state))
                throw new InvalidOperationException("Missing call cancellation state before the wire Cancel.");

            caller.Cancel();
            try
            {
                await pending.WaitAsync(ct);
                throw new InvalidOperationException("The cancelled call returned a result.");
            }
            catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.Cancelled) { }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }

            if (await target.Reply.Task.WaitAsync(ct) != (reverse ? 1 : 2))
                throw new InvalidOperationException("The cancellation callback reached the wrong endpoint.");
            // The handler can finish while its token callback is still running.
            // No test-held lease should be needed to pin this exact generation.
            while (receiver.ActiveCalls != 0 || receiver.CallCancellations.TryGetValue(request, out _))
                await Task.Delay(1, ct);
            if (state.RequestId != request || state.Reason != ServerCallCancellationReason.RemoteCancel)
                throw new InvalidOperationException("The callback lost its terminal or its pooled owner.");

            await CheckBothDirections().WaitAsync(TimeSpan.FromSeconds(10), ct);
            if ((await client.CheckHealthAsync(ct)).Outcome != SharpLinkHealthProbeOutcome.Success ||
                target.Exited.Task.IsCompleted || state.RequestId != request)
                throw new InvalidOperationException("Unrelated traffic waited for the cancellation callback.");
        }
        finally
        {
            target.Release.TrySetResult();
            caller.Cancel();
        }

        await target.Exited.Task.WaitAsync(ct);
        await CheckBothDirections();
        while (!pair.Forward.Clean || !pair.Reverse.Clean)
            await Task.Delay(1, ct);
        if (peer.State != PeerSessionState.Active || server.Peers.ActiveSessionCount != 1)
            throw new InvalidOperationException("The original peer connection was lost.");

        async Task CheckBothDirections()
        {
            if (await toHub.PingAsync(ct) != 1 || await toWorker.PingAsync(ct) != 2)
                throw new InvalidOperationException("A side call returned the wrong identity.");
        }
    }

    private sealed class Endpoint(int id, CancellationToken guard) : IPeerCancellation
    {
        internal IPeerCancellation Other = null!;
        internal readonly TaskCompletionSource Registered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<int> Reply = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask<int> PingAsync(CancellationToken ct) => ValueTask.FromResult(id);

        public async ValueTask WaitAsync(CancellationToken ct, SharpLinkParentDeadline parent = default)
        {
            var registration = ct.Register(OnRemoteCancel);
            Registered.TrySetResult();
            try { await _entered.Task.WaitAsync(guard); }
            finally { registration.Unregister(); }
        }

        private void OnRemoteCancel()
        {
            _entered.TrySetResult();
            try
            {
                // Never pass the already cancelled parent token to this independent call.
                var value = Other.PingAsync(CancellationToken.None).AsTask()
                    .WaitAsync(TimeSpan.FromSeconds(10), guard).GetAwaiter().GetResult();
                Reply.TrySetResult(value);
                Release.Task.WaitAsync(guard).GetAwaiter().GetResult();
            }
            catch (Exception error)
            {
                Reply.TrySetException(error);
                throw;
            }
            finally { Exited.TrySetResult(); }
        }

        public IAsyncEnumerable<int> StreamAsync(CancellationToken ct, SharpLinkParentDeadline parent = default)
            => throw new NotSupportedException();
    }
}
