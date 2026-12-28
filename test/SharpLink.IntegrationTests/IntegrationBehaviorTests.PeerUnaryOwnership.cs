namespace SharpLink.IntegrationTests;

public partial class IntegrationBehaviorTests
{
    [Test]
    public async Task ReverseUnaryRejectsOnlyTheOverBudgetCallAndReturnsBytesOnCancellationAndFailure()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        var ready = new TaskCompletionSource<IPeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var device = new ConnectionBehaviorService
        {
            EndpointId = "worker",
            SlowUnaryStarted = new(TaskCreationOptions.RunContinuationsAsynchronously),
            ContinueSlowUnary = release.Task
        };
        var builder = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .AddService<IConnectionBehaviorService>(new ConnectionBehaviorService())
            .OnPeerConnected(session => { ready.TrySetResult(session); });
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = builder.Build();
        await server.StartAsync(ct);
        await using var client = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port)
            .UseRequestTimeout().RequireContract<IConnectionBehaviorService>()
            .UseRuntime(options => options.FlowControl.MaxDecodedBytesInFlightPerServer = sizeof(int))
            .AddService<IConnectionBehaviorService>(device).Build();
        await client.ConnectAsync(ct);
        var peer = await ready.Task.WaitAsync(ct);
        var reverse = peer.GetProxy<IConnectionBehaviorService>();
        var forward = client.GetProxy<IConnectionBehaviorService>();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            // SlowAsync and PingAsync each have exactly one fixed-width int argument.
            var first = reverse.SlowAsync(17, cancel.Token).AsTask();
            await device.SlowUnaryStarted!.Task.WaitAsync(ct);
            try
            {
                await reverse.PingAsync(1).AsTask().WaitAsync(ct);
                throw new InvalidOperationException("Two reverse calls held the same four-byte budget.");
            }
            catch (SharpLinkException error) when (IsReverseArgumentLimit(error)) { }

            Ensure(await reverse.GetEndpointIdAsync().AsTask().WaitAsync(ct) == "worker",
                "a call with no arguments must not consume the payload budget");
            Ensure(await forward.PingAsync(2).AsTask().WaitAsync(ct) == 3,
                "reverse rejection must not interrupt forward calls");

            cancel.Cancel();
            try
            {
                await first.WaitAsync(ct);
                throw new InvalidOperationException("The held reverse call ignored cancellation.");
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.Cancelled) { }

            // Local cancellation can precede remote completion. Only tolerate the
            // same byte reservation until the remote handler observes its token.
            while (true)
            {
                try
                {
                    Ensure(await reverse.PingAsync(4).AsTask().WaitAsync(ct) == 5,
                        "cancelled reverse invocation did not release its payload");
                    break;
                }
                catch (SharpLinkException error) when (IsReverseArgumentLimit(error))
                {
                    await Task.Delay(5, ct);
                }
            }

            // Task.Delay rejects -2 synchronously inside the service. Its fault
            // must not pin the only available int argument owner.
            device.ContinueSlowUnary = null;
            try
            {
                await reverse.SlowAsync(-2, ct);
                throw new InvalidOperationException("The service failure was lost.");
            }
            catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.Internal) { }
            Ensure(await reverse.PingAsync(6).AsTask().WaitAsync(ct) == 7 &&
                peer.State == PeerSessionState.Active, "the failed handler leaked its byte reservation");
        }
        finally
        {
            cancel.Cancel();
            release.TrySetResult();
        }

        static bool IsReverseArgumentLimit(SharpLinkException error) =>
            error.Code == SharpLinkErrorCode.ResourceExhausted &&
            error.DetailCode == SharpLinkErrorDetails.ResourceExhausted.ServerDecodedBytes;
    }
}
