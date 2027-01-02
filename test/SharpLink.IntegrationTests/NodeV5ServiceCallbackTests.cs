namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    [Arguments(RpcLifetime.Call)]
    [Arguments(RpcLifetime.Session)]
    [Arguments(RpcLifetime.Singleton)]
    public async Task SuccessfulReplyCannotPublishItsFinalCancellationToADisposedInstance(RpcLifetime lifetime)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        using var resume = new ManualResetEventSlim();
        var entered = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var old = new Counter(2);
        old.Nested = (value, token) =>
        {
            token.Register(() =>
            {
                entered.TrySetResult(Volatile.Read(ref old.Released));
                resume.Wait(ct);
                exited.TrySetResult(Volatile.Read(ref old.Released));
            });
            return new(value);
        };
        var pipe = "n5-callback-success-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api").Build();
        await using var service = await server.CreateServiceAsync<INodeV5Counter>(_ => old, lifetime, Expose.On("api"), ct);
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("hub", pipe).AllowAnonymous("hub").Build();
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var peer = await client.OpenSessionAsync("hub", ct);
        Retirement retired;
        try
        {
            Check(await peer.GetProxy<INodeV5Counter>().Add(40, ct) == 42, "Final cleanup changed a successful reply.");
            Check(await entered.Task.WaitAsync(ct) == 0, "The successful handler's instance was already disposed.");
            retired = (await service.RemoveServiceAsync(cancellationToken: ct)).Retirement;
            Check(!await retired.DrainAsync(TimeSpan.Zero, ct) && retired.RemainingCalls == 1 &&
                !retired.WhenReleased.IsCompleted && old.Released == 0, "Retirement missed the completion callback.");
        }
        finally { resume.Set(); }
        await retired.WaitAsync(ct);
        Check(await exited.Task.WaitAsync(ct) == 0 && old.Released == 1 && retired.RemainingCalls == 0,
            "Successful completion did not release exactly once after its callback.");
    }

    [Test]
    public void CancellationClaimPrecedesPublicationToServiceCallbacks()
    {
        using var source = new DeadlineCancellation(Timeout.InfiniteTimeSpan, TimeProvider.System, default);
        Check(!source.HasPendingCallbacks, "An unclaimed call acquired a cleanup hold.");
        Check(source.TryReserveStop(), "Could not reserve cancellation.");
        try
        {
            Check(!source.Token.IsCancellationRequested && source.HasPendingCallbacks,
                "The activation could be released between the cancellation decision and publication.");
        }
        finally { source.PublishCancellation(); }
        Check(source.Token.IsCancellationRequested && !source.HasPendingCallbacks,
            "A completed cancellation retained a spurious hold.");
    }

    [Test]
    [Arguments(RpcLifetime.Call)]
    [Arguments(RpcLifetime.Session)]
    [Arguments(RpcLifetime.Singleton)]
    public async Task RetiredServiceKeepsItsRunningCancellationCallbackAfterReturningAdmission(RpcLifetime lifetime)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasedDuringCallback = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var old = new Counter(1);
        old.Nested = async (value, token) =>
        {
            // Leave the registration with the call token. Disposing it inside
            // the handler would itself wait for the callback before returning.
            token.Register(() =>
            {
                cancelling.TrySetResult();
                release.Wait(ct);
                releasedDuringCallback.TrySetResult(Volatile.Read(ref old.Released));
            });
            entered.TrySetResult();
            await cancelling.Task.WaitAsync(ct);
            token.ThrowIfCancellationRequested();
            return value;
        };

        var pipe = "n5-callback-retire-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api").Build();
        await server.UpdateAdmissionAsync(new(1, 1, 1, 1), cancellationToken: ct);
        await using var service = await server.CreateServiceAsync<INodeV5Counter>(_ => old, lifetime, Expose.On("api"), ct);
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("hub", pipe).AllowAnonymous("hub").Build();
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var peer = await client.OpenSessionAsync("hub", ct);
        var pending = peer.GetProxy<INodeV5Counter>().Add(40, ct).AsTask();
        Retirement retired;
        Task disposing;
        try
        {
            await entered.Task.WaitAsync(ct);
            retired = (await service.ReplaceServiceAsync(new Counter(2), cancellationToken: ct)).Retirement;
            Check(!await retired.DrainAsync(TimeSpan.Zero, ct), "Grace expiry released a live handler.");
            await ExpectAsync<SharpLinkException>(() => pending.WaitAsync(ct), e => e.Code == SharpLinkErrorCode.Cancelled);
            // A shared instance has no call-owned cleanup. A per-call owner
            // must keep its permit through disposal, even after replacement.
            if (lifetime != RpcLifetime.Call)
                while (server.AdmissionSnapshot.Active != 0) await Task.Delay(1, ct);
            Check(retired.RemainingCalls == 1 && !retired.WhenReleased.IsCompleted && old.Released == 0,
                "The instance was released under its running callback.");
            var next = await client.OpenSessionAsync("hub", ct);
            var proxy = next.GetProxy<INodeV5Counter>();
            if (lifetime == RpcLifetime.Call)
            {
                await ExpectAsync<SharpLinkException>(() => proxy.Add(40, ct).AsTask(),
                    e => e.Code == SharpLinkErrorCode.ResourceExhausted &&
                        e.DetailCode == SharpLinkErrorDetails.ResourceExhausted.AdmissionConcurrency);
                Check(server.AdmissionSnapshot.Active == 1, "The pending call disposal lost its permit.");
            }
            else Check(await proxy.Add(40, ct) == 42, "The callback held the only permit.");
            await server.StopAsync(TimeSpan.Zero, ct);
            disposing = server.DisposeAsync().AsTask();
            Check(!retired.WhenReleased.IsCompleted && old.Released == 0 && !disposing.IsCompleted,
                "Shutdown detached from a live service.");
        }
        finally { release.Set(); }

        await retired.WaitAsync(ct);
        await disposing.WaitAsync(ct);
        Check(await releasedDuringCallback.Task.WaitAsync(ct) == 0 && retired.RemainingCalls == 0 &&
            retired.ReferencesReleased && old.Released == 1, "The instance must be disposed once after the callback.");
    }

    // Drive native admission directly so the test can stop the dispatch
    // between the cancellation claim, callback publication and cleanup.
    private static async Task<RpcServiceCall<IJsonQuotaProbe>> AdmitCallbackProbeAsync(
        RpcService<IJsonQuotaProbe> service, string session, CancellationToken token, DeadlineCancellation? source = null)
    {
        var generation = service.Primary.Values.Single();
        var contract = generation.Contract;
        var lease = await service.Node.AcquireAsync<IJsonQuotaProbe>(null, "api", null, session,
            contract.ContractId, contract.Methods.Single().MethodId, generation.Generation, token, source);
        NodeTelemetry.Lease(1);
        return lease;
    }

    [Test]
    public Task DeferredCallDisposalKeepsAdmissionAfterTheCallbackReturns()
        => CheckCallbackDisposalAsync(detach: false, flushFirst: true);

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public Task DetachedCallKeepsTheSourceThroughBothFlushAndServiceDisposal(bool flushFirst)
        => CheckCallbackDisposalAsync(detach: true, flushFirst);

    private static async Task CheckCallbackDisposalAsync(bool detach, bool flushFirst)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        await using var node = SharpLinkNode.CreateBuilder().Gateway("api").AllowAnonymous("api").Build();
        await node.UpdateAdmissionAsync(new(1, 1, 1, 1), cancellationToken: ct);
        var held = new DelayedReturn();
        await using var service = await node.CreateServiceAsync<IJsonQuotaProbe>(
            _ => held, RpcLifetime.Call, Expose.On("api"), ct);
        await node.StartAsync(ct);
        using var resume = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var source = new DeadlineCancellation(Timeout.InfiniteTimeSpan, TimeProvider.System, default);
        var token = source.Token;
        await using var lease = await AdmitCallbackProbeAsync(service, "first", token, source);
        try
        {
            await lease.ActivateAsync("first");
            source.Token.Register(() =>
            {
                entered.TrySetResult();
                resume.Wait(ct);
            });
            source.Stop();
            await entered.Task.WaitAsync(ct);
            lease.DeferRelease(source);
            if (detach) source.DetachService();
            if (flushFirst) source.Dispose();
            resume.Set();

            // Only the asynchronous disposal remains. Another session
            // still cannot enter the same generation under a limit of one.
            await held.Disposing.Task.WaitAsync(ct);
            await ExpectAsync<SharpLinkException>(async () =>
            {
                await using var unexpected = await AdmitCallbackProbeAsync(service, "second", ct);
            }, e => e.Code == SharpLinkErrorCode.ResourceExhausted &&
                e.DetailCode == SharpLinkErrorDetails.ResourceExhausted.AdmissionConcurrency);
            Check(node.AdmissionSnapshot == new NodeAdmissionSnapshot(1, 0, 1, 0),
                "Pending disposal lost the call or identity permit.");
            Check(token.WaitHandle.WaitOne(0) && held.Disposals == 1,
                "Deferred disposal lost the invocation token before the service returned.");
        }
        finally
        {
            resume.Set();
            held.Release.TrySetResult();
        }
        while (node.AdmissionSnapshot.Active != 0) await Task.Delay(1, ct);
        if (!flushFirst)
        {
            Check(token.WaitHandle.WaitOne(0), "The physical flush still owns the source.");
            source.Dispose();
        }
        while (!SourceDisposed(token)) await Task.Delay(1, ct);
        Check(held.Disposals == 1, "Both completion paths released the same instance.");
        await using var next = await AdmitCallbackProbeAsync(service, "second", ct);
        Check(node.AdmissionSnapshot.Active == 1, "Disposal did not return exactly one permit.");
    }

    private sealed class SynchronousCallbackCleanup(Action dispose) : IJsonQuotaProbe, IDisposable
    {
        public ValueTask<int> Hold(int id, CancellationToken cancellationToken) => new(id);
        public void Dispose() => dispose();
    }

    [Test]
    public async Task PublishingReservedCancellationCannotRunServiceCleanupOnTheReader()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var publishingThread = 0;
        var inline = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = new SynchronousCallbackCleanup(() =>
            inline.TrySetResult(Volatile.Read(ref publishingThread) == Environment.CurrentManagedThreadId));
        await using var node = SharpLinkNode.CreateBuilder().Gateway("api").AllowAnonymous("api").Build();
        await using var service = await node.CreateServiceAsync<IJsonQuotaProbe>(
            _ => probe, RpcLifetime.Call, Expose.On("api"), ct);
        await node.StartAsync(ct);
        using var source = new DeadlineCancellation(Timeout.InfiniteTimeSpan, TimeProvider.System, default);
        await using var lease = await AdmitCallbackProbeAsync(service, "first", source.Token, source);
        await lease.ActivateAsync("first");

        // Pause the reader after its Cancel claim. Let dispatch finish
        // before the reader publishes cancellation with no registrations.
        Check(source.TryReserveStop(), "Could not reserve cancellation.");
        try
        {
            lease.DeferRelease(source);
            source.Dispose();
        }
        finally
        {
            Volatile.Write(ref publishingThread, Environment.CurrentManagedThreadId);
            try { source.PublishCancellation(); }
            finally { Volatile.Write(ref publishingThread, 0); }
        }

        // Reusing the same thread after PublishCancellation returns is safe.
        Check(!await inline.Task.WaitAsync(ct), "The cancellation publisher ran application disposal inline.");
    }
}
