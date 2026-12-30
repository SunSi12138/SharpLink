namespace SharpLink.IntegrationTests;

public sealed class PeerUploadFailureTests
{
    [Test]
    [Arguments("upload", true)]
    [Arguments("duplex", true)]
    [Arguments("named", true)]
    [Arguments("upload", false)]
    [Arguments("duplex", false)]
    [Arguments("named", false)]
    public Task ProducerFailureReleasesTheWholePublishedCall(string shape, bool reverse)
        => CheckFailureAsync(shape, reverse, delayNotification: false);

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public Task DuplexCancelBeforeFirstOutputRestoresCreditAfterDelayedNotification(bool reverse)
        => CheckFailureAsync("duplex", reverse, delayNotification: true);

    private static async Task CheckFailureAsync(string shape, bool reverse, bool delayNotification)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = guard.Token;
        var ready = new TaskCompletionSource<IPeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var endpoint = new Endpoint();
        var listener = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .UseRuntime(Configure).UsePeerInboundConcurrency(1).AddService<IPeerFlowProbe>(endpoint)
            .OnPeerConnected(peer => { ready.TrySetResult(peer); });
        var port = ((IPEndPoint)listener.Transport!.LocalEndPoint!).Port;
        await using var server = listener.Build();
        await server.StartAsync(ct);
        await using var client = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port)
            .UseRuntime(Configure).DisableRequestTimeout().UsePeerInboundConcurrency(1)
            .AddService<IPeerFlowProbe>(endpoint).Build();
        await client.ConnectAsync(ct);
        var peer = await ready.Task.WaitAsync(ct);
        var pair = await PeerFlowPair.CaptureAsync(client, peer, ct);
        var direction = reverse ? pair.Reverse : pair.Forward;
        var proxy = reverse ? peer.GetProxy<IPeerFlowProbe>() : client.GetProxy<IPeerFlowProbe>();
        if (direction.Client.Session.CompressionProfile is not null ||
            direction.Client.Session.NormalFramePayloadCapacity >= 60_000)
            throw new InvalidOperationException("The large error tail must exceed ordinary queue capacity.");

        // The duplex tail fits. The other shapes cannot deliver even their input error.
        var error = new SharpLinkException(SharpLinkErrorCode.Internal,
            shape == "duplex" ? "input failed" : new string('x', 60_000));
        using var stop = new CancellationTokenSource();
        var sibling = Signal();
        var notifying = Signal();
        var release = Signal();
        CancellationTokenRegistration registration = default;
        var pending = InvokeAsync();
        try
        {
            try
            {
                await pending.WaitAsync(TimeSpan.FromSeconds(10), ct);
                throw new InvalidOperationException("The failed producer returned success.");
            }
            catch (SharpLinkException failure) when (ReferenceEquals(failure, error)) { }

            // The output reader has already disposed. Without a call-level Cancel,
            // item 2 consumes the entire window and item 3 waits for credit forever.
            if (delayNotification)
            {
                // Cancel has reached the server, but the suspended MoveNext
                // has yet to receive cancellation through its linked token.
                await notifying.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
                if (endpoint.OutputToken.IsCancellationRequested ||
                    direction.ServerFlow.SendConnectionCredit != direction.Server.Session.NegotiatedOptions?.ConnectionReceiveWindowBytes)
                    throw new InvalidOperationException("The first output must still be suspended before acquiring credit.");
            }
            endpoint.Write.TrySetResult();
            await endpoint.Exited.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            release.TrySetResult();
            while (!direction.Clean)
                await Task.Delay(1, ct);
            if (peer.State != PeerSessionState.Active || await proxy.PingAsync(ct) != 42)
                throw new InvalidOperationException("The original Peer lost its inbound slot or connection.");
        }
        catch (Exception failure) when (failure is TimeoutException || ct.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"shape={shape} reverse={reverse} delayNotification={delayNotification} " +
                $"request={direction.Server.LastAcceptedRequestId} notifying={notifying.Task.IsCompleted} " +
                $"write={endpoint.Write.Task.IsCompleted} exited={endpoint.Exited.Task.IsCompleted} " +
                $"clientCalls={direction.Client.ActiveCallCount} pending={direction.Client.PendingCalls.Count} " +
                $"reservations={direction.Client.CallAdmissionReservationCount} serverCalls={direction.Server.ActiveCalls} " +
                $"cancellations={direction.Server.CallCancellations.Count} bindings={direction.Server.PreparedBindings.Snapshot().Users} " +
                $"client[{Describe(direction.Client.Session, direction.ClientFlow)}] " +
                $"server[{Describe(direction.Server.Session, direction.ServerFlow)}]", failure);
        }
        finally
        {
            release.TrySetResult();
            stop.Cancel();
            endpoint.Write.TrySetResult();
            sibling.TrySetResult();
            await pending.WaitAsync(ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await registration.DisposeAsync();
        }

        async Task InvokeAsync()
        {
            if (shape == "duplex")
            {
                await foreach (var _ in proxy.DuplexAsync(true, Input(), stop.Token)) { }
            }
            else if (shape == "named")
                await proxy.NamedAsync(true, Input(), BlockedSibling(), stop.Token);
            else
                await proxy.UploadAsync(true, Input(), stop.Token);
        }

        async IAsyncEnumerable<int> Input()
        {
            yield return 1;
            await endpoint.Started.Task.WaitAsync(ct);
            if (shape == "named")
                await sibling.Task.WaitAsync(ct);
            if (delayNotification)
            {
                // Register after the output pump linked its lifetime. This callback
                // runs first and holds propagation to the iterator until it exits.
                registration = endpoint.InvocationToken.Register(() =>
                {
                    notifying.TrySetResult();
                    release.Task.WaitAsync(ct).GetAwaiter().GetResult();
                });
            }
            throw error;
        }

        async IAsyncEnumerable<int> BlockedSibling([EnumeratorCancellation] CancellationToken token = default)
        {
            yield return 4;
            sibling.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        }

        static void Configure(SharpLinkRuntimeOptions options)
        {
            options.FlowControl.MaxSendQueueBytes = 64 * 1024;
            options.FlowControl.StreamReceiveWindowBytes = sizeof(int);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task OrdinaryUploadFailureNotifiesThePeerBeforeJoiningProducerCallbacks(bool oversized)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var endpoint = new Endpoint();
        var listener = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .AddService<IPeerFlowProbe>(endpoint);
        var port = ((IPEndPoint)listener.Transport!.LocalEndPoint!).Port;
        await using var server = listener.Build();
        await server.StartAsync(ct);
        await using var client = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port)
            .UseRuntime(static options => options.FlowControl.MaxSendQueueBytes = 64 * 1024)
            .DisableRequestTimeout().Build();
        await client.ConnectAsync(ct);
        var error = new SharpLinkException(SharpLinkErrorCode.Internal, oversized ? new string('x', 65536) : "failed");
        var observed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var proxy = client.GetProxy<IPeerFlowProbe>();
        try
        {
            await proxy.UploadAsync(true, Input(), ct);
            throw new InvalidOperationException("A failed producer returned success.");
        }
        catch (SharpLinkException failure) when (ReferenceEquals(failure, error)) { }
        if (!await observed.Task.WaitAsync(ct) || await proxy.PingAsync(ct) != 42)
            throw new InvalidOperationException("The producer callback prevented remote completion.");

        async IAsyncEnumerable<int> Input([EnumeratorCancellation] CancellationToken token = default)
        {
            yield return 1;
            await endpoint.Started.Task.WaitAsync(ct);
            // Leave the registration on the producer token after the iterator exits.
            token.Register(() => observed.TrySetResult(endpoint.Exited.Task.Wait(TimeSpan.FromSeconds(5), ct)));
            throw error;
        }
    }

    private static string Describe(RpcSession session, StreamFlowController flow)
        => $"connected={session.IsConnected} queued={session.QueuedSendBytes} routes={session.StreamManager.ActiveStreamCount} " +
           $"preCredit={session.PreCreditSerializedBytes}/{session.PreCreditSerializedWaiterCount} " +
           $"activeSend={flow.ActiveSendStreamCount} retainedSend={flow.RetainedSendStreamCount} " +
           $"retainedReceive={flow.RetainedReceiveStreamCount} waiters={flow.PendingSendCreditWaiterCount} " +
           $"sendCredit={flow.SendConnectionCredit} receiveCredit={Volatile.Read(ref ReceiveCredit(flow))} " +
           $"window={session.NegotiatedOptions?.ConnectionReceiveWindowBytes}";

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_receiveConnectionCredit")]
    private static extern ref long ReceiveCredit(StreamFlowController flow);

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class Endpoint : IPeerFlowProbe
    {
        internal readonly TaskCompletionSource Started = Signal();
        internal readonly TaskCompletionSource Write = Signal();
        internal readonly TaskCompletionSource Exited = Signal();

        public ValueTask<int> PingAsync(CancellationToken ct) => ValueTask.FromResult(42);

        public async ValueTask<int> UploadAsync(bool hold, IAsyncEnumerable<int> values,
            CancellationToken ct, SharpLinkParentDeadline deadline = default)
        {
            try
            {
                await foreach (var item in values.WithCancellation(ct))
                    if (item == 1)
                        Started.TrySetResult();
                return 0;
            }
            finally { Exited.TrySetResult(); }
        }

        public ValueTask<int> NamedAsync(bool hold, IAsyncEnumerable<int> left, IAsyncEnumerable<int> right,
            CancellationToken ct, SharpLinkParentDeadline deadline = default) => UploadAsync(hold, left, ct);

        internal CancellationToken InvocationToken { get; private set; }
        internal CancellationToken OutputToken { get; private set; }

        public IAsyncEnumerable<int> DuplexAsync(bool hold, IAsyncEnumerable<int> values,
            CancellationToken ct, SharpLinkParentDeadline deadline = default)
        {
            InvocationToken = ct;
            return OutputAsync(values, ct);
        }

        private async IAsyncEnumerable<int> OutputAsync(IAsyncEnumerable<int> values,
            [EnumeratorCancellation] CancellationToken ct)
        {
            OutputToken = ct;
            try
            {
                await foreach (var item in values.WithCancellation(ct))
                {
                    if (item == 1)
                        Started.TrySetResult();
                    await Write.Task.WaitAsync(ct);
                    yield return 2;
                    yield return 3;
                }
            }
            finally { Exited.TrySetResult(); }
        }

        public ValueTask PostAsync(int value, CancellationToken ct, SharpLinkParentDeadline deadline = default)
            => throw new NotSupportedException();

        public ValueTask NotifyAsync(bool hold, IAsyncEnumerable<int> values,
            CancellationToken ct, SharpLinkParentDeadline deadline = default) => throw new NotSupportedException();
    }
}
