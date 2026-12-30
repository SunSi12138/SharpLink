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
    [Arguments(false)]
    [Arguments(true)]
    public Task BlockedPeerStreamWorkerDoesNotOwnTheRemainingBurst(bool directTcp) =>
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
                Ensure((peer.PeerStreamQueue is not null) == (directTcp && Environment.ProcessorCount >= 4),
                    "only an eligible TCP burst should use the shared dispatch queue");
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
        }, directTcp);

    [Test, NotInParallel]
    public async Task BlockedPeerIteratorAllowsReverseCallsAndReusesACanceledSiblingPermit()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = guard.Token;
        using var resumeIterator = new ManualResetEventSlim();
        using var resumeSibling = new ManualResetEventSlim();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var target = new BlockingPeerIterator(resumeIterator, ct);
        var ready = new TaskCompletionSource<IPeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var listener = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .UseRuntime(options =>
            {
                options.FlowControl.MaxConcurrentCallsPerConnection = 2;
                options.FlowControl.MaxConcurrentCallsPerServer = 2;
            })
            .AddService<IProjectionProbe>(target)
            .OnPeerConnected(ready.CapturePeer);
        var port = ((IPEndPoint)listener.Transport!.LocalEndPoint!).Port;
        await using var server = (SharpLinkServer)listener.Build();
        await server.StartAsync(ct);
        await using var client = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port)
            .DisableRequestTimeout().RequireContract<IProjectionProbe>()
            .AddService<IConnectionBehaviorService>(new ConnectionBehaviorService { EndpointId = "dialer" }).Build();
        await client.ConnectAsync(ct);
        var peer = await ready.Task.WaitAsync(ct);
        var pair = await PeerFlowPair.CaptureAsync(client, peer, ct);
        var connection = pair.Forward.Server;
        var forward = client.GetProxy<IProjectionProbe>();
        var reverse = peer.GetProxy<IConnectionBehaviorService>();
        var parked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workers = 0;
        server.BeforePeerWorkerInvocationForTests = () =>
        {
            if (Interlocked.Increment(ref workers) == 2)
            {
                parked.TrySetResult();
                resumeSibling.Wait(ct);
            }
        };

        await using (var held = forward.WatchAsync(11, 12, ct).GetAsyncEnumerator(ct))
        {
            try
            {
                // Wait for the actual second MoveNext in user code. The first item
                // must reach the client without requiring this producer to return.
                var first = held.MoveNextAsync().AsTask();
                await target.Blocked.Task.WaitAsync(ct);
                Ensure(await first.WaitAsync(ct) && held.Current == 11, "first output reached the same socket");
                var usePeerWorkers = Environment.ProcessorCount >= 4;
                Ensure((connection.PeerStreamQueue is not null) == usePeerWorkers &&
                       (pair.Forward.Client.PeerReadProgress is not null) == usePeerWorkers,
                    "the negotiated TCP stream must exercise the matching dispatch and receive paths");
                var heldBytes = server.DecodedBytesInFlightForDiagnostics;
                Ensure(heldBytes > 0 && Owns(1) && Volatile.Read(ref workers) == 1,
                    "the active iterator retains its own arguments and permit");

                await CancelSiblingAsync(heldBytes);
                await WaitForNStudyAsync(() => Owns(1) && server.DecodedBytesInFlightForDiagnostics == heldBytes, ct);
                Ensure(Volatile.Read(ref target.Started) == 1, "the canceled sibling never entered user code");
                var values = await CollectAsync(forward.WatchAsync(31, 32, ct)).WaitAsync(ct);
                Ensure(values.SequenceEqual([31, 32]) && Volatile.Read(ref workers) == 3,
                    "another stream reused the second permit and delivered its own arguments and EOF");
            }
            finally
            {
                server.BeforePeerWorkerInvocationForTests = null;
                resumeSibling.Set();
                resumeIterator.Set();
            }

            Ensure(await held.MoveNextAsync().AsTask().WaitAsync(ct) && held.Current == 12 &&
                !await held.MoveNextAsync().AsTask().WaitAsync(ct), "the blocked stream kept its second item and EOF");
        }

        await WaitForNStudyAsync(() => Owns(0) && server.PendingCallAdmissionsForDiagnostics == 0 &&
            server.DecodedBytesInFlightForDiagnostics == 0 && pair.Forward.Clean && pair.Reverse.Clean, ct);
        Ensure(peer.State == PeerSessionState.Active && server.Peers.ActiveSessionCount == 1,
            "both directions drained on the original connection");

        async Task CancelSiblingAsync(long heldBytes)
        {
            await using var sibling = forward.WatchAsync(21, 22, cancel.Token).GetAsyncEnumerator(cancel.Token);
            var pending = sibling.MoveNextAsync().AsTask();
            try
            {
                await parked.Task.WaitAsync(ct);
                Ensure(connection.CallCancellations.TryCapture(connection.LastAcceptedRequestId,
                    static (id, state) => state.CaptureLease(id), out var lease) && lease.TryAcquire(),
                    "the second stream has its own cancellation registration");
                try
                {
                    cancel.Cancel();
                    await WaitForNStudyAsync(() => lease.State.InvocationToken.IsCancellationRequested, ct);
                    Ensure(lease.State.Reason == ServerCallCancellationReason.RemoteCancel,
                        "the physical reader delivered the caller's Cancel");
                }
                finally { lease.ReleaseUse(); }

                Ensure(await reverse.GetEndpointIdAsync().AsTask().WaitAsync(ct) == "dialer",
                    "reverse traffic completed with both forward workers blocked");
                Ensure(Owns(2) && server.DecodedBytesInFlightForDiagnostics > heldBytes,
                    "cancellation cannot return a blocked worker's physical owners");
            }
            finally { resumeSibling.Set(); }
            try
            {
                await pending.WaitAsync(ct);
                throw new InvalidOperationException("The canceled sibling completed normally.");
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.Cancelled) { }
        }

        bool Owns(int count) => connection.ActiveCalls == count && server.ActiveCallCountForDiagnostics == count &&
            connection.PreparedBindings.Snapshot().Users == count && connection.CallCancellations.Count == count;
    }

    private sealed class BlockingPeerIterator(ManualResetEventSlim resume, CancellationToken guard) : IProjectionProbe
    {
        internal readonly TaskCompletionSource Blocked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Started;

        public ValueTask<int> AddAsync(int x, int y, CancellationToken cancellationToken) => ValueTask.FromResult(x + y);

        public async IAsyncEnumerable<int> WatchAsync(
            int x, int y, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Started);
            await Task.CompletedTask;
            yield return x;
            if (x == 11)
            {
                Blocked.TrySetResult();
                resume.Wait(guard);
            }
            cancellationToken.ThrowIfCancellationRequested();
            yield return y;
        }
    }

    private static async Task WithEarlyPeerAsync(Func<SharpLinkServer, ServerConnectionState,
        IConnectionBehaviorService, ConnectionBehaviorService, ICompressionService, NStudyOutboundProbe, CancellationToken, Task> run,
        bool directTcp = false)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var target = new ConnectionBehaviorService { SlowCallStarted = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var writer = new NStudyOutboundProbe(frame => frame.Header.Type == ProtocolV2FrameType.Response);
        var listener = SharpLinkServerBuilder.Create();
        if (directTcp)
            listener.UseTcp(0, IPAddress.Loopback);
        else
            listener.UseTransport(new NStudyFenceListener(
                new SocketServerTransportListener(new IPEndPoint(IPAddress.Loopback, 0)), writer, firstOnly: true));
        listener.UseRuntime(options => options.FlowControl.MaxSendQueueBytes = 32 * 1024)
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
