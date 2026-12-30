namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    [Test, NotInParallel]
    public Task PeerWorkerUsesTheInterceptorChainCapturedBeforeTheThreadHop() =>
        WithEarlyPeerAsync(async (server, peer, service, _, _, _, ct) =>
        {
            var original = new NStudyDeferredFenceInvocation();
            Ensure(server.TryReplaceInterceptors([original]).Succeeded, "publish the first chain");
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var resume = new ManualResetEventSlim();
            server.BeforePeerWorkerInvocationForTests = () =>
            {
                if (entered.TrySetResult())
                    resume.Wait(ct);
            };
            try
            {
                var first = service.PingAsync(17).AsTask();
                await entered.Task.WaitAsync(ct);
                Ensure(server.DecodedBytesInFlightForDiagnostics > 0 && peer.PreparedBindings.Snapshot().Users == 1,
                    "the worker owns both the argument copy and its exact binding");
                Ensure(server.TryReplaceInterceptors([]).Succeeded, "publish the empty chain");
                // A synchronously paused worker cannot block either the reader
                // or an independent request on the same physical connection.
                Ensure(await service.PingAsync(41).AsTask().WaitAsync(ct) == 42 && !first.IsCompleted,
                    "only the second request bypasses the old interceptor");
                resume.Set();
                await original.Entered.Task.WaitAsync(ct);
                Ensure(!first.IsCompleted && server.DecodedBytesInFlightForDiagnostics > 0,
                    "the pending interceptor retains its original arguments");
                original.Release();
                Ensure(await first.WaitAsync(ct) == 18, "the original argument survived the next read");
            }
            finally
            {
                server.BeforePeerWorkerInvocationForTests = null;
                resume.Set();
                original.Release();
            }
        });

    [Test, NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public Task PeerArgumentBudgetEndsBeforeAnOutstandingResponseSend(bool suspended) =>
        WithEarlyPeerAsync(async (server, peer, _, _, echo, writer, ct) =>
        {
            const int length = 16 * 1024;
            var barrier = new NStudyDeferredFenceInvocation();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var workers = 0;
            server.BeforePeerWorkerInvocationForTests = () =>
            {
                if (Interlocked.Increment(ref workers) == 2)
                    entered.TrySetResult();
            };
            try
            {
                writer.StartRecording();
                var firstValue = Enumerable.Repeat((byte)0x17, length).ToArray();
                var secondValue = Enumerable.Repeat((byte)0x51, length + 1).ToArray();
                var first = echo.EchoBytesAsync(firstValue).AsTask();
                await writer.FlushEntered.Task.WaitAsync(ct);
                await WaitForNStudyAsync(() => peer.ActiveCalls == 0 && peer.PreparedBindings.Snapshot().Users == 0, ct);
                var held = peer.Session.QueuedSendBytes;
                Ensure(held > length && held < 24 * 1024, "one response occupies most of the ordinary queue");
                if (suspended)
                    Ensure(server.TryReplaceInterceptors([barrier]).Succeeded, "hold the second invocation");
                var second = echo.EchoBytesAsync(secondValue).AsTask();
                await entered.Task.WaitAsync(ct);
                if (suspended)
                {
                    await barrier.Entered.Task.WaitAsync(ct);
                    Ensure(server.DecodedBytesInFlightForDiagnostics > 0, "pending invocation owns the payload");
                    barrier.Release();
                }

                await WaitForNStudyAsync(() => server.DecodedBytesInFlightForDiagnostics == 0, ct);
                Ensure(!first.IsCompleted && !second.IsCompleted && peer.ActiveCalls == 1 &&
                    peer.PreparedBindings.Snapshot().Users == 1 && peer.Session.QueuedSendBytes == held,
                    "the blocked response retains its permit and binding but releases the input budget");
                writer.Release();
                Ensure((await first.WaitAsync(ct)).SequenceEqual(firstValue) &&
                    (await second.WaitAsync(ct)).SequenceEqual(secondValue),
                    "both physical responses survive the capacity wait");
            }
            finally
            {
                server.BeforePeerWorkerInvocationForTests = null;
                barrier.Release();
                writer.Release();
            }
        });

    [Test, NotInParallel]
    public Task PeerStreamCancellationBeforeWorkerEntrySkipsUserCodeAndReclaimsTheCopy() =>
        WithEarlyPeerAsync(async (server, peer, service, target, _, _, ct) =>
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var resume = new ManualResetEventSlim();
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
            server.BeforePeerWorkerInvocationForTests = () =>
            {
                entered.TrySetResult();
                resume.Wait(ct);
            };
            try
            {
                await using var stream = service.SlowRangeAsync(2, 0, cancel.Token).GetAsyncEnumerator(cancel.Token);
                var first = stream.MoveNextAsync().AsTask();
                await entered.Task.WaitAsync(ct);
                Ensure(peer.CallCancellations.TryCapture(peer.LastAcceptedRequestId,
                    static (id, state) => state.CaptureLease(id), out var lease) && lease.TryAcquire(),
                    "the stream is registered before publication to a worker");
                try
                {
                    cancel.Cancel();
                    await WaitForNStudyAsync(() => lease.State.InvocationToken.IsCancellationRequested, ct);
                    Ensure(server.DecodedBytesInFlightForDiagnostics > 0 && peer.ActiveCalls == 1,
                        "cancellation cannot return a queued worker's physical owners");
                }
                finally { lease.ReleaseUse(); }
                resume.Set();
                try
                {
                    await first.WaitAsync(ct);
                    throw new InvalidOperationException("The canceled stream unexpectedly completed normally.");
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
                catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.Cancelled) { }
                await WaitForNStudyAsync(() => peer.ActiveCalls == 0, ct);
                Ensure(!target.SlowCallStarted!.Task.IsCompleted, "no user code after cancellation won entry");
            }
            finally
            {
                server.BeforePeerWorkerInvocationForTests = null;
                resume.Set();
            }
        });

    [Test, NotInParallel]
    public Task BlockedPeerStreamWorkerDoesNotOwnTheRemainingBurst() =>
        WithEarlyPeerAsync(async (server, peer, service, _, _, _, ct) =>
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var resume = new ManualResetEventSlim();
            var workers = 0;
            server.BeforePeerWorkerInvocationForTests = () =>
            {
                if (Interlocked.Increment(ref workers) == 1)
                {
                    entered.TrySetResult();
                    resume.Wait(ct);
                }
            };
            var first = ConsumeAsync(3);
            try
            {
                await entered.Task.WaitAsync(ct);
                var siblings = Enumerable.Range(1, 16).Select(ConsumeAsync).ToArray();
                await Task.WhenAll(siblings).WaitAsync(ct);
                await WaitForNStudyAsync(() => peer.ActiveCalls == 1 && peer.PreparedBindings.Snapshot().Users == 1, ct);
                Ensure(!first.IsCompleted && server.DecodedBytesInFlightForDiagnostics > 0 &&
                    Volatile.Read(ref workers) == 17, "all other workers completed while the first still owned its copy");
            }
            finally
            {
                server.BeforePeerWorkerInvocationForTests = null;
                resume.Set();
            }
            await first.WaitAsync(ct);

            async Task ConsumeAsync(int length)
            {
                var expected = 0;
                await foreach (var value in service.SlowRangeAsync(length, 0, ct))
                    Ensure(value == expected++, "the stream kept its own order");
                Ensure(expected == length, "each stream kept its original arguments and EOF");
            }
        });

    private static async Task WithEarlyPeerAsync(Func<SharpLinkServer, ServerConnectionState,
        IConnectionBehaviorService, ConnectionBehaviorService, ICompressionService, NStudyOutboundProbe, CancellationToken, Task> run)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var target = new ConnectionBehaviorService { SlowCallStarted = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var writer = new NStudyOutboundProbe(frame => frame.Header.Type == ProtocolV2FrameType.Response);
        var listener = SharpLinkServerBuilder.Create()
            .UseTransport(new NStudyFenceListener(
                new SocketServerTransportListener(new IPEndPoint(IPAddress.Loopback, 0)), writer, firstOnly: true))
            .UseRuntime(options => options.FlowControl.MaxSendQueueBytes = 32 * 1024)
            .AddService<IConnectionBehaviorService>(target)
            .AddService<ICompressionService>(new CompressionService())
            .OnPeerConnected(_ =>
            {
                ready.TrySetResult();
                return ValueTask.CompletedTask;
            });
        var port = ((IPEndPoint)listener.Transport!.LocalEndPoint!).Port;
        await using var server = (SharpLinkServer)listener.Build();
        await server.StartAsync(ct);
        await using var client = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port)
            .DisableRequestTimeout().RequireContract<IConnectionBehaviorService>().RequireContract<ICompressionService>()
            .AddService<IConnectionBehaviorService>(new ConnectionBehaviorService()).Build();
        await client.ConnectAsync(ct);
        await ready.Task.WaitAsync(ct);
        var peer = NStudyServerConnection(server);
        var service = client.GetProxy<IConnectionBehaviorService>();
        Ensure(await service.PingAsync(0).AsTask().WaitAsync(ct) == 1, "warm the singleton");
        await peer.Session.FlushSendQueueAsync(ct);
        await WaitForNStudyAsync(Idle, ct);
        try { await run(server, peer, service, target, client.GetProxy<ICompressionService>(), writer, ct); }
        finally { writer.Release(); }
        await WaitForNStudyAsync(Idle, ct);
        Ensure(peer.Session.IsConnected && await service.PingAsync(7).AsTask().WaitAsync(ct) == 8,
            "reuse the original peer after all owners have returned");
        await WaitForNStudyAsync(Idle, ct);

        bool Idle() => peer.ActiveCalls == 0 && peer.CallCancellations.Count == 0 &&
            peer.PreparedBindings.Snapshot().Users == 0 && server.DecodedBytesInFlightForDiagnostics == 0;
    }
}
