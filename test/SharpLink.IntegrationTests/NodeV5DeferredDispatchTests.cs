namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    private sealed class DispatchProbe(Func<CancellationToken, Task> run, Task cleanup) : IJsonQuotaProbe, IAsyncDisposable
    {
        internal int Disposals;
        internal readonly TaskCompletionSource Disposing = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<int> Hold(int id, CancellationToken cancellationToken)
        {
            await run(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            return id;
        }

        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref Disposals);
            Disposing.TrySetResult();
            return new(cleanup);
        }
    }

    [Test]
    [NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SuccessfulCallReturnsAdmissionAfterCallbackBeforeAStalledResponseFlush(bool observe)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source == NodeTelemetry.ActivitySource,
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded
        };
        if (observe) ActivitySource.AddActivityListener(listener);
        using var resume = new ManualResetEventSlim();
        var writing = CreditSignal();
        var flush = CreditSignal();
        var callback = CreditSignal();
        var first = new DispatchProbe(token =>
        {
            token.Register(() =>
            {
                callback.TrySetResult();
                resume.Wait(ct);
            });
            return Task.CompletedTask;
        }, Task.CompletedTask);
        var second = new DispatchProbe(_ => Task.CompletedTask, Task.CompletedTask);
        var activations = 0;
        var wire = new RecoveryWire
        {
            WriteBatch = async (direction, writer, bytes, token) =>
            {
                if (direction == 1 && bytes.Length >= 16 && (PeerOp)bytes.Span[1] == PeerOp.Response &&
                    writing.TrySetResult())
                    await flush.Task.WaitAsync(token);
                return await writer.WriteAsync(bytes, token);
            }
        };
        await using var server = SharpLinkNode.CreateBuilder()
            .Listen("api", _ => ValueTask.FromResult<IServerTransportListener>(wire)).AllowAnonymous("api").Build();
        await server.UpdateAdmissionAsync(new(1, 1, 1, 1), cancellationToken: ct);
        await using var service = await server.CreateServiceAsync<IJsonQuotaProbe>(_ =>
            Interlocked.Increment(ref activations) == 1 ? first : second, RpcLifetime.Call, Expose.On("api"), ct);
        await using var client = SharpLinkNode.CreateBuilder().Dial("api", () => new RecoveryDialer(wire))
            .AllowAnonymous("api").Build();
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        await using var slow = await client.OpenSessionAsync("api", ct);
        await using var free = await client.OpenSessionAsync("api", ct);
        var next = free.GetProxy<IJsonQuotaProbe>();
        var pending = slow.GetProxy<IJsonQuotaProbe>().Hold(11, ct).AsTask();
        try
        {
            await Task.WhenAll(writing.Task, callback.Task).WaitAsync(ct);
            Check(server.AdmissionSnapshot.Active == 1 && first.Disposals == 0 && !pending.IsCompleted,
                "The application lease did not cover the running callback.");
            await ExpectAsync<SharpLinkException>(() => next.Hold(22, ct).AsTask(),
                error => error.Code == SharpLinkErrorCode.ResourceExhausted &&
                    error.DetailCode == SharpLinkErrorDetails.ResourceExhausted.AdmissionConcurrency);
            resume.Set();
            await first.Disposing.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            while (server.AdmissionSnapshot.Active != 0) await Task.Delay(1, ct);
            Check(await next.Hold(33, ct) == 33 && !pending.IsCompleted && first.Disposals == 1,
                "The writer kept the only business permit after the callback and disposal finished.");
        }
        finally
        {
            resume.Set();
            flush.TrySetResult();
            Check(await pending.WaitAsync(ct) == 11, "The pending response was lost.");
        }
        Check(activations == 2, "The pending call or the rejected attempt ran unexpectedly.");
        while (server.AdmissionSnapshot.Active != 0) await Task.Delay(1, ct);
        Check(first.Disposals == 1 && second.Disposals == 1 && server.AdmissionSnapshot == default,
            "A stale response released the wrong service or returned the permit twice.");
    }

    [Test]
    public async Task FaultedDeferredDisposalReturnsOnlyItsOwnPermitAfterSameSessionDispatchReuse()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var resumeCallback = new ManualResetEventSlim();
        static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstEntered = Signal();
        var cancelling = Signal();
        var removed = Signal();
        var cleanup = Signal();
        var secondEntered = Signal();
        var finishSecond = Signal();

        var first = new DispatchProbe(async token =>
        {
            token.Register(() =>
            {
                cancelling.TrySetResult();
                resumeCallback.Wait(ct);
            });
            firstEntered.TrySetResult();
            await cancelling.Task.WaitAsync(ct);
        }, cleanup.Task);
        var second = new DispatchProbe(token =>
        {
            secondEntered.TrySetResult();
            return finishSecond.Task.WaitAsync(token);
        }, Task.CompletedTask);
        var last = new DispatchProbe(_ => Task.CompletedTask, Task.CompletedTask);
        var activations = 0;
        var clock = new RetryCancellationClock();
        var pipe = "n5-deferred-dispatch-" + Guid.NewGuid().ToString("N");
        var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api")
            .ConfigureRuntime(b => b.UseTimeProvider(clock)).Build();
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("api", pipe).AllowAnonymous("api").Build();
        try
        {
            await server.UpdateAdmissionAsync(new(2, 2, 2, 2), cancellationToken: ct);
            var service = await server.CreateServiceAsync<IJsonQuotaProbe>(_ =>
                Interlocked.Increment(ref activations) switch { 1 => first, 2 => second, _ => last },
                RpcLifetime.Call, Expose.On("api"), ct);
            await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
            var peer = await client.OpenSessionAsync("api", ct);
            var proxy = peer.CreateProxy<IJsonQuotaProbe>();
            await proxy.PrepareAsync(TimeSpan.FromSeconds(5), ct);

            // Finish disposes the inbound timer after Remove puts the only
            // dispatch back in this session's pool. The callback still runs.
            clock.OnDispose = () => removed.TrySetResult();
            var cancelled = proxy.Service.Hold(1, caller.Token).AsTask();
            await firstEntered.Task.WaitAsync(ct);
            await caller.CancelAsync();
            await ExpectAsync<OperationCanceledException>(() => cancelled.WaitAsync(ct),
                error => error.CancellationToken == caller.Token);
            await removed.Task.WaitAsync(ct);
            Check(cancelling.Task.IsCompletedSuccessfully && first.Disposals == 0,
                "Dispatch returned before cancellation or disposed under the callback.");

            var active = proxy.Service.Hold(2, ct).AsTask();
            await secondEntered.Task.WaitAsync(ct);
            resumeCallback.Set();
            await first.Disposing.Task.WaitAsync(ct);
            Check(server.AdmissionSnapshot == new NodeAdmissionSnapshot(2, 0, 1, 0) && second.Disposals == 0,
                "The detached cleanup lost its permit or disposed the next call.");
            await ExpectAsync<SharpLinkException>(() => proxy.Service.Hold(3, ct).AsTask(),
                error => error.Code == SharpLinkErrorCode.ResourceExhausted &&
                    error.DetailCode == SharpLinkErrorDetails.ResourceExhausted.AdmissionConcurrency);

            cleanup.SetException(new InvalidOperationException("Injected deferred service disposal failure."));
            while (server.AdmissionSnapshot.Active == 2) await Task.Delay(1, ct);
            Check(server.AdmissionSnapshot.Active == 1 && !active.IsCompleted && second.Disposals == 0,
                "The old failure released or terminated the running invocation.");
            Check(await proxy.Service.Hold(4, ct) == 4, "The released permit could not be reused.");
            await last.Disposing.Task.WaitAsync(ct);
            while (server.AdmissionSnapshot.Active == 2) await Task.Delay(1, ct);
            var retirement = (await service.RemoveServiceAsync(cancellationToken: ct)).Retirement;
            Check(retirement.RemainingCalls == 1 && !retirement.WhenReleased.IsCompleted,
                "The surviving invocation lost its physical lease.");
            finishSecond.SetResult();
            Check(await active.WaitAsync(ct) == 2, "The surviving invocation lost its response.");
            await retirement.WaitAsync(ct);
            Check(server.AdmissionSnapshot == default && activations == 3 &&
                first.Disposals == 1 && second.Disposals == 1 && last.Disposals == 1,
                "Deferred failure leaked a permit or released the wrong service.");
        }
        finally
        {
            resumeCallback.Set();
            cleanup.TrySetResult();
            finishSecond.TrySetResult();
            await server.DisposeAsync().AsTask().WaitAsync(ct);
        }
    }
}
