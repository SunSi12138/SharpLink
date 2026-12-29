namespace SharpLink.IntegrationTests;

public partial class IntegrationBehaviorTests
{
    [Test]
    public Task ReverseUnaryRejectsOnlyTheOverBudgetCallAndReturnsBytesOnCancellationAndFailure()
        => CheckPeerArgumentOwnershipAsync(reverse: true);

    [Test]
    public Task ForwardUnaryRejectsOnlyTheOverBudgetCallAndReturnsBytesOnCancellationAndFailure()
        => CheckPeerArgumentOwnershipAsync(reverse: false);

    [Test]
    public async Task CompressedPeerArgumentsKeepTheirSingleDecodedReservation()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        var decoder = new CountingCompressionProvider(new TestCompressionProvider());
        var ready = new TaskCompletionSource<IPeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var listener = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .AddService<ICompressionService>(new CompressionService())
            .OnPeerConnected(peer => { ready.TrySetResult(peer); })
            .UseRuntime(options =>
            {
                options.Compression.Providers.Add(decoder);
                // The decoded request and its envelope fit once, but not twice.
                options.FlowControl.MaxDecodedBytesInFlightPerServer = 40 * 1024;
            });
        var port = ((IPEndPoint)listener.Transport!.LocalEndPoint!).Port;
        await using var server = listener.Build();
        await server.StartAsync(ct);
        await using var client = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port)
            .UseRequestTimeout().RequireContract<ICompressionService>()
            .UseRuntime(options => options.Compression.Providers.Add(new TestCompressionProvider()))
            .AddService<IConnectionBehaviorService>(new ConnectionBehaviorService()).Build();
        await client.ConnectAsync(ct);
        await ready.Task.WaitAsync(ct);
        var payload = Enumerable.Repeat((byte)0x41, 32 * 1024).ToArray();
        var response = await client.GetProxy<ICompressionService>().EchoBytesAsync(payload).AsTask().WaitAsync(ct);
        Ensure(decoder.DecompressCount == 1 && response.SequenceEqual(payload),
            "peer scheduling should retain the decoded argument owner without copying or charging it again");
    }

    private static async Task CheckPeerArgumentOwnershipAsync(bool reverse)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        var ready = new TaskCompletionSource<IPeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = new ConnectionBehaviorService
        {
            EndpointId = "held",
            SlowUnaryStarted = new(TaskCreationOptions.RunContinuationsAsynchronously),
            ContinueSlowUnary = release.Task
        };
        var builder = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .UseRuntime(options => options.FlowControl.MaxDecodedBytesInFlightPerServer = sizeof(int))
            .AddService<IConnectionBehaviorService>(reverse ? new ConnectionBehaviorService() : held)
            .OnPeerConnected(session => { ready.TrySetResult(session); });
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = builder.Build();
        await server.StartAsync(ct);
        await using var client = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port)
            .UseRequestTimeout().RequireContract<IConnectionBehaviorService>()
            .UseRuntime(options => options.FlowControl.MaxDecodedBytesInFlightPerServer = sizeof(int))
            .AddService<IConnectionBehaviorService>(reverse ? held : new ConnectionBehaviorService()).Build();
        await client.ConnectAsync(ct);
        var peer = await ready.Task.WaitAsync(ct);
        var callback = peer.GetProxy<IConnectionBehaviorService>();
        var forward = client.GetProxy<IConnectionBehaviorService>();
        var target = reverse ? callback : forward;
        var opposite = reverse ? forward : callback;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            // SlowAsync and PingAsync each have exactly one fixed-width int argument.
            var first = target.SlowAsync(17, cancel.Token).AsTask();
            await held.SlowUnaryStarted!.Task.WaitAsync(ct);
            try
            {
                await target.PingAsync(1).AsTask().WaitAsync(ct);
                throw new InvalidOperationException("Two same-direction calls held the same four-byte budget.");
            }
            catch (SharpLinkException error) when (IsPeerArgumentLimit(error)) { }

            Ensure(await target.GetEndpointIdAsync().AsTask().WaitAsync(ct) == "held",
                "a call with no arguments must not consume the payload budget");
            Ensure(await opposite.PingAsync(2).AsTask().WaitAsync(ct) == 3,
                "rejection must not interrupt the opposite direction");

            cancel.Cancel();
            try
            {
                await first.WaitAsync(ct);
                throw new InvalidOperationException("The held peer call ignored cancellation.");
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.Cancelled) { }

            // Local cancellation can precede remote completion. Only tolerate the
            // same byte reservation until the remote handler observes its token.
            while (true)
            {
                try
                {
                    Ensure(await target.PingAsync(4).AsTask().WaitAsync(ct) == 5,
                        "cancelled peer invocation did not release its payload");
                    break;
                }
                catch (SharpLinkException error) when (IsPeerArgumentLimit(error))
                {
                    await Task.Delay(5, ct);
                }
            }

            // Task.Delay rejects -2 synchronously inside the service. Its fault
            // must not pin the only available int argument owner.
            held.ContinueSlowUnary = null;
            try
            {
                await target.SlowAsync(-2, ct);
                throw new InvalidOperationException("The service failure was lost.");
            }
            catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.Internal) { }
            Ensure(await target.PingAsync(6).AsTask().WaitAsync(ct) == 7 &&
                peer.State == PeerSessionState.Active, "the failed handler leaked its byte reservation");
        }
        finally
        {
            cancel.Cancel();
            release.TrySetResult();
        }

        static bool IsPeerArgumentLimit(SharpLinkException error) =>
            error.Code == SharpLinkErrorCode.ResourceExhausted &&
            error.DetailCode == SharpLinkErrorDetails.ResourceExhausted.ServerDecodedBytes;
    }
}
