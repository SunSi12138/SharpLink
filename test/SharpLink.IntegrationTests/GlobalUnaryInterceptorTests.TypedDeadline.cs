namespace SharpLink.IntegrationTests;

public sealed partial class GlobalUnaryInterceptorTests
{
    [Test]
    [NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task TypedDeadlineKeepsLogicalOutcomeAcrossLateOuterFault(bool cancel)
    {
        await VerifyLateOuterFaultAsync(cancel, deadline: true);
        if (cancel)
            await VerifyLateOuterFaultAsync(cancel: true, deadline: false);
    }

    private static async Task VerifyLateOuterFaultAsync(bool cancel, bool deadline)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var caller = new CancellationTokenSource();
        var service = new GlobalUnaryProbe();
        var stage = new HoldAfterTypedNext();
        var sb = SharpLinkServerBuilder.Create().ReplaceService<IGlobalUnaryProbe>(service);
        var cb = SharpLinkClientBuilder.Create().AddTypedInterceptor(stage);
        if (deadline) cb.UseRequestTimeout(TimeSpan.FromSeconds(2));
        else cb.DisableRequestTimeout();
        ConnectTransports(sb, cb, sharedMemory: false);
        await using var server = sb.Build();
        await using var client = cb.Build();
        await server.StartAsync(guard.Token);
        await client.ConnectAsync(guard.Token);
        var proxy = client.CreateProxy<IGlobalUnaryProbe>();
        await proxy.PrepareAsync(TimeSpan.FromSeconds(5), guard.Token);
        using var pre = new CancellationTokenSource();
        pre.Cancel();
        try
        {
            _ = await proxy.Service.EchoAsync(0, pre.Token);
            throw new Exception("Pre-cancelled invocation dispatched.");
        }
        catch (OperationCanceledException ex) when (ex.CancellationToken == pre.Token) { }
        Check(stage.Entries == 0 && service.Entries == 0, "pre-cancellation precedes the typed chain");

        var reply = proxy.Service.EchoAsync(7, cancel ? caller.Token : default).AsTask();
        try
        {
            await stage.Pending.Registered.Task.WaitAsync(guard.Token);
            Check(!reply.IsCompleted && service.Entries == 1, "the reply arrived and only the outer hook is held");
            if (cancel)
                caller.Cancel();
            try
            {
                _ = await reply.WaitAsync(guard.Token);
                throw new Exception("Logical wait should have stopped.");
            }
            catch (SharpLinkException ex) when (!cancel && ex.Code == SharpLinkErrorCode.DeadlineExceeded) { }
            catch (OperationCanceledException ex) when (cancel && ex.CancellationToken == caller.Token) { Check(deadline || ex is TaskCanceledException, "caller-only wait preserves TaskCanceledException"); }
            Check(stage.Pending.Consumptions == 0, "logical terminal must not consume the held physical hook");
        }
        finally { stage.Pending.Complete(1); }
        await stage.Exited.Task.WaitAsync(guard.Token);
        Check(stage.Pending.Consumptions == 1 && stage.Entries == 1 && service.Entries == 1,
            "one interceptor entry, one downstream invocation, one physical consumption");
        Check(await proxy.Service.EchoAsync(8) == 8 && service.Entries == 2 && stage.Entries == 2,
            "the same proxy serves the next call without a stale result");
        Check(((ISharpLinkClientDrainInspector)client).ActiveCallCount == 0, "logical calls drained");
    }

    private sealed class HoldAfterTypedNext : ISharpLinkInterceptor
    {
        internal int Entries;
        internal PendingReply Pending { get; } = new();
        internal TaskCompletionSource Exited { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
            TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
        {
            var first = Interlocked.Increment(ref Entries) == 1;
            var result = await next.InvokeAsync(request).ConfigureAwait(false);
            if (!first)
                return result;
            try
            {
                _ = await Pending.Start().ConfigureAwait(false);
                throw new InvalidOperationException("late outer fault");
            }
            finally { Exited.TrySetResult(); }
        }
    }
}
