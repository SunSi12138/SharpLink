namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test, MatrixDataSource]
    public async Task GraceReachesCallsCountedOnAnUnmatchedOutboundPipeline(
        [Matrix(false, true)] bool installed, [Matrix(false, true)] bool cancellable)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var caller = new CancellationTokenSource();
        var ct = guard.Token;
        var pipe = "n5-grace-" + Guid.NewGuid().ToString("N");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var instance = new Counter(2)
        {
            Nested = async (number, token) =>
            {
                if (number == 42) return number;
                using var registration = token.Register(() => cancelled.TrySetResult());
                entered.SetResult();
                await resume.Task.WaitAsync(ct);
                return number;
            }
        };
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api").Build();
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("dial", pipe).AllowAnonymous("dial").Build();
        await using var service = await server.CreateServiceAsync<INodeV5Counter>(instance, Expose.On("api"), ct);
        if (installed)
            await client.ReplaceInterceptorsAsync([SharpLinkInterceptorRegistration.RequestMessages<int>(
                static (_, _) => throw new InvalidOperationException("The scalar call has no input stream."))], outbound: true);
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var peer = await client.OpenSessionAsync("dial", ct);
        var proxy = peer.GetProxy<INodeV5Counter>();
        var pending = proxy.Add(1, cancellable ? caller.Token : default).AsTask();
        try
        {
            await entered.Task.WaitAsync(ct);
            var retired = (await client.ReplaceInterceptorsAsync([], outbound: true)).Retirement;
            Check(retired is { RemainingCalls: 1, RemainingStreams: 0, ReferencesReleased: false },
                "The old chain lost a captured call.");
            await CancelChangeObserversAsync(retired, ct);
            Check(!cancelled.Task.IsCompleted && !pending.IsCompleted, "Observer cancellation reached the call.");
            Check(!await retired.DrainAsync(TimeSpan.Zero, ct), "An executing call was reported released.");
            await ExpectAsync<SharpLinkException>(() => pending.WaitAsync(ct),
                error => error.Code == SharpLinkErrorCode.Unavailable);
            await cancelled.Task.WaitAsync(ct);
            await retired.WaitAsync(ct);
            Check(retired.RemainingCalls == 0 && !caller.IsCancellationRequested &&
                await proxy.Add(40, ct) == 42 && peer.IsActive, "Grace expiry escaped the displaced pipeline.");
        }
        finally
        {
            resume.TrySetResult();
            try { await pending.WaitAsync(ct); }
            catch (Exception) when (pending.IsCompleted || ct.IsCancellationRequested) { }
        }
    }

    [Test, MatrixDataSource, NotInParallel]
    public async Task APausedOutputRetainsTheOriginalCancellationCauseAfterRetirement(
        [Matrix(false, true)] bool callerFirst, [Matrix(false, true)] bool installed)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var caller = new CancellationTokenSource();
        var ct = guard.Token;
        var pipe = "n5-pause-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api").Build();
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("dial", pipe).AllowAnonymous("dial").Build();
        await using var service = await server.CreateServiceAsync<INodeV5Counter>(new Counter(0), Expose.On("api"), ct);
        if (installed)
            await client.ReplaceInterceptorsAsync([SharpLinkInterceptorRegistration.RequestMessages<int>(
                static (_, _) => throw new InvalidOperationException("A download has no input stream."))], outbound: true);
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var peer = await client.OpenSessionAsync("dial", ct);
        var proxy = peer.GetProxy<INodeV5Counter>();
        using var samples = new FailureSamples();
        await using var reader = proxy.Count(512, caller.Token).GetAsyncEnumerator();
        Check(await reader.MoveNextAsync() && reader.Current == 0, "The first output was not delivered.");
        var retired = (await client.ReplaceInterceptorsAsync([], outbound: true)).Retirement;
        Check(retired is { RemainingCalls: 1, RemainingStreams: 1, ReferencesReleased: false },
            "The paused output was not charged to the original chain.");
        if (callerFirst) caller.Cancel();
        else Check(!await retired.DrainAsync(TimeSpan.Zero, ct), "The paused stream completed before grace expiry.");
        await retired.WaitAsync(ct);
        // Replay the cached outcome only after automatic cleanup, deliberately
        // cancelling the caller late so the reader must retain the first cause.
        if (!callerFirst) caller.Cancel();
        Task Next() => reader.MoveNextAsync().AsTask().WaitAsync(ct);
        if (callerFirst)
            await ExpectAsync<OperationCanceledException>(Next, error => error.CancellationToken == caller.Token);
        else
            await ExpectAsync<SharpLinkException>(Next, error => error.Code == SharpLinkErrorCode.Unavailable);
        var code = callerFirst ? SharpLinkErrorCode.Cancelled : SharpLinkErrorCode.Unavailable;
        var source = callerFirst ? "caller" : "framework";
        CheckFailureEvent(samples.Calls.Single(), code, "Stream", source, true);
        CheckFailureEvent(samples.Attempts.Single(), code, "Stream", source, true);
        Check(peer.IsActive && peer.ReservedStreamBytes == 0, "The reader leaked credit or closed its connection.");
    }

    [Test, NotInParallel]
    public Task CallerCancellationAlreadyVisibleAtAttemptEntryPreventsSubmission()
        => CheckAttemptEntryCancellationAsync(cancelConsumer: null);

    [Test, MatrixDataSource, NotInParallel]
    public Task DistinctOutputTokensPreventSubmissionAtAttemptEntry([Matrix(false, true)] bool cancelConsumer)
        => CheckAttemptEntryCancellationAsync(cancelConsumer);

    private static async Task CheckAttemptEntryCancellationAsync(bool? cancelConsumer)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var caller = new CancellationTokenSource();
        using var consumer = cancelConsumer.HasValue ? new CancellationTokenSource() : null;
        var signal = cancelConsumer == true ? consumer! : caller;
        using var resume = new ManualResetEventSlim();
        var ct = guard.Token;
        var pipe = "n5-caller-" + Guid.NewGuid().ToString("N");
        var calls = 0;
        var instance = new Counter(2)
        {
            Nested = (value, _) =>
            {
                Interlocked.Increment(ref calls);
                return new(value);
            }
        };
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api").Build();
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("dial", pipe).AllowAnonymous("dial").Build();
        await using var service = await server.CreateServiceAsync<INodeV5Counter>(instance, Expose.On("api"), ct);
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var peer = await client.OpenSessionAsync("dial", ct);
        var proxy = peer.CreateProxy<INodeV5Counter>();
        await proxy.PrepareAsync(TimeSpan.FromSeconds(5), ct);
        Task? cancelled = null;
        CancellationTokenRegistration registration = default;
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var observer = new ActivityListener
        {
            ShouldListenTo = source => source == NodeTelemetry.ActivitySource,
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStarted = activity =>
            {
                if (activity.Kind != ActivityKind.Client || activity.OperationName != "rpc.attempt" || cancelled != null) return;
                // The new callback must delay all earlier registrations. The
                // original token is already signalled before OpenCall runs.
                registration = signal.Token.Register(() =>
                {
                    blocked.SetResult();
                    resume.Wait(ct);
                });
                cancelled = signal.CancelAsync();
            }
        };
        ActivitySource.AddActivityListener(observer);
        // With distinct tokens a late registration can block propagation
        // from either source to the async iterator's combined token.
        await using var output = consumer == null ? null : proxy.Service.Count(1, caller.Token).GetAsyncEnumerator(consumer.Token);
        Task pending = output == null ? proxy.Service.Add(1, caller.Token).AsTask() : output.MoveNextAsync().AsTask();
        try
        {
            await blocked.Task.WaitAsync(ct);
            Check(signal.IsCancellationRequested && cancelled is { IsCompleted: false }, "The caller was not held.");
            await ExpectAsync<OperationCanceledException>(() => pending.WaitAsync(ct), e => e.CancellationToken == signal.Token);
            if (consumer != null)
                Check(!(signal == consumer ? caller : consumer).IsCancellationRequested, "Cancellation escaped to the other token.");
            Check(Volatile.Read(ref calls) == 0 && Volatile.Read(ref instance.Produced) == 0,
                "Cancellation visible during preparation was ignored at submission.");
        }
        finally
        {
            resume.Set();
            if (cancelled != null) await cancelled.WaitAsync(ct);
            registration.Dispose();
            if (!pending.IsCompleted) await CancelFailedInterceptorCallAsync(pending, caller, ct);
        }
        Check(await proxy.Service.Add(40, ct) == 42 && calls == 1 && peer.IsActive, "The next request was affected.");
    }
}
