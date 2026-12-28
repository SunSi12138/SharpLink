namespace SharpLink.IntegrationTests;

public partial class IntegrationBehaviorTests
{
    [Test]
    public async Task AReverseUnaryBurstDuringSynchronousWorkKeepsForwardTrafficAlive()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = timeout.Token;
        var peerReady = new TaskCompletionSource<IPeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseForward = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hub = new ConnectionBehaviorService
        {
            SlowUnaryStarted = new(TaskCreationOptions.RunContinuationsAsynchronously),
            ContinueSlowUnary = releaseForward.Task
        };
        using var gate = new ManualResetEventSlim();
        var worker = new BoundedSynchronousWorker(gate, ct);
        var builder = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .AddService<IConnectionBehaviorService>(hub)
            .OnPeerConnected(session => { peerReady.TrySetResult(session); });
        int port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = builder.Build();
        await server.StartAsync(ct);
        await using var client = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port)
            .UseRequestTimeout().RequireContract<IConnectionBehaviorService>()
            .UseProtocol(options => options.MaxFramePayloadBytes = 64 * 1024)
            .UseRuntime(options =>
            {
                options.FlowControl.StreamReceiveWindowBytes = 1024;
                options.FlowControl.ConnectionReceiveWindowBytes = 1024;
                options.FlowControl.MaxSendQueueBytes = 32 * 1024;
            })
            .AddService<ICompressionService>(worker).Build();
        await client.ConnectAsync(ct);
        var peer = await peerReady.Task.WaitAsync(ct);
        var service = peer.GetProxy<ICompressionService>();
        Ensure(await service.EchoBytesAsync(new byte[] { 1 }) is [1], "warm reverse unary");
        var caller = client.GetProxy<IConnectionBehaviorService>();
        var forward = caller.SlowAsync(42, ct).AsTask();
        await hub.SlowUnaryStarted!.Task.WaitAsync(ct);
        var busy = service.EchoBytesAsync(new byte[] { 0 }).AsTask();
        var additional = new List<Task<byte[]>>();
        try
        {
            await worker.Started.Task.WaitAsync(ct);
            // All requests are below the frame ceiling. The listener has its
            // default send budget, and the replies are each just one byte.
            for (byte i = 2; i <= 5; i++)
            {
                var block = new byte[32 * 1024];
                block[0] = i;
                additional.Add(service.EchoBytesAsync(block).AsTask());
            }
            // No stream data or stream credit is involved. Keep the synchronous
            // handler busy only until the reader makes progress or the bounded pause ends.
            await Task.WhenAny(forward, Task.WhenAll(additional), Task.Delay(TimeSpan.FromSeconds(2), ct));
        }
        finally
        {
            gate.Set();
            releaseForward.TrySetResult();
        }
        // Join all pending operations even if the physical connection failed.
        var all = Task.WhenAll(additional.Cast<Task>().Append(busy).Append(forward));
        try { await all.WaitAsync(ct); }
        catch (Exception error)
        {
            throw new InvalidOperationException(
                $"Reverse unary burst interrupted the connection. Forward={forward.Status}, peer={peer.State}.",
                all.Exception ?? error);
        }
        Ensure(await forward == 42 && await busy is [0], "held calls must finish");
        for (var i = 0; i < additional.Count; i++)
            Ensure((await additional[i])[0] == i + 2, "the reverse unary response must reach its own caller");
        Ensure(peer.State == PeerSessionState.Active && await caller.PingAsync(3) == 4,
            "both directions must stay on the physical connection");
    }

    private sealed class BoundedSynchronousWorker(ManualResetEventSlim gate, CancellationToken token)
        : ICompressionService
    {
        internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ValueTask<byte[]> EchoBytesAsync(byte[] value)
        {
            if (value[0] == 0)
            {
                Started.TrySetResult();
                if (!gate.Wait(TimeSpan.FromSeconds(6), token))
                    throw new TimeoutException("The reverse handler was not released.");
            }
            return ValueTask.FromResult(new byte[] { value[0] });
        }
        public ValueTask NotifyBytesAsync(byte[] value) => throw new NotSupportedException();
        public ValueTask NotifyStreamBytesAsync(IAsyncEnumerable<byte[]> values) => throw new NotSupportedException();
        public ValueTask NotifyStreamWithHeaderAsync(byte[] header, IAsyncEnumerable<byte[]> values)
            => throw new NotSupportedException();
        public ValueTask<int> UploadBytesWithHeaderAsync(byte[] header, IAsyncEnumerable<byte[]> values)
            => throw new NotSupportedException();
        public ValueTask<int> UploadBytesAsync(IAsyncEnumerable<byte[]> values) => throw new NotSupportedException();
        public IAsyncEnumerable<byte[]> DownloadBytesAsync(int count, int size) => throw new NotSupportedException();
        public IAsyncEnumerable<byte[]> DuplexBytesAsync(IAsyncEnumerable<byte[]> values)
            => throw new NotSupportedException();
    }
}
