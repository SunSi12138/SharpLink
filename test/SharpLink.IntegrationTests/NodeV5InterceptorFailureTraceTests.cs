using System.IO.Pipelines;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    // Arm after binding. The interceptor starts the first timer, the physical
    // call starts the second. Delay only that second callback past the budget.
    private sealed class OuterBudgetClock : TimeProvider
    {
        private readonly ManualTimeProvider _clock = new();
        private int _timers = -1;
        internal void Arm() => Volatile.Write(ref _timers, 0);
        internal int Timers => Volatile.Read(ref _timers);
        internal void Advance(TimeSpan delay) => _clock.Advance(delay);
        public override long TimestampFrequency => _clock.TimestampFrequency;
        public override long GetTimestamp() => _clock.GetTimestamp();
        public override DateTimeOffset GetUtcNow() => _clock.GetUtcNow();
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (state is DeadlineCancellation && Timers >= 0 && Interlocked.Increment(ref _timers) == 2)
                dueTime += TimeSpan.FromSeconds(10);
            return _clock.CreateTimer(callback, state, dueTime, period);
        }
    }

    [Test]
    [NotInParallel]
    [Arguments("deadline")]
    [Arguments("caller")]
    [Arguments("deadline-then-caller")]
    public async Task AttemptReportsTheWinningInterceptorBudgetCause(string cause)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var caller = new CancellationTokenSource();
        var ct = guard.Token;
        var clock = new OuterBudgetClock();
        var budget = TimeSpan.FromMilliseconds(100);
        var requests = new Pipe();
        var replies = new Pipe();
        await using var remote = new DrainPipe(replies, requests);
        await using var node = SharpLinkNode.CreateBuilder()
            .UseLimits(new() { CallTimeout = budget })
            .ConfigureRuntime(builder => builder.UseTimeProvider(clock))
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(requests, replies)))
            .AllowAnonymous("wire").Build();
        await node.ReplaceInterceptorsAsync([SharpLinkInterceptorRegistration.Around<int, int>(
            static (value, _, next) => next.InvokeAsync(value))], outbound: true, cancellationToken: ct);
        var wire = new WirePeer(remote, ct);
        await using var peer = await OpenBudgetPeerAsync(node, wire, ct);
        var proxy = peer.CreateProxy<INodeV5Counter>();
        var binding = proxy.PrepareAsync(TimeSpan.FromSeconds(5), ct).AsTask();
        await wire.GrantAsync(0, 1, node.ResolveContract(typeof(INodeV5Counter)).Contract, 0x1000001);
        await binding.WaitAsync(ct);

        var source = NodeTelemetry.ActivitySource;
        var attempt = new TaskCompletionSource<Activity>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var listener = new ActivityListener
        {
            ShouldListenTo = candidate => candidate == source,
            Sample = static (ref ActivityCreationOptions<ActivityContext> options) => options.Name == "rpc.attempt"
                ? ActivitySamplingResult.AllDataAndRecorded : ActivitySamplingResult.None,
            ActivityStopped = activity =>
            {
                if (activity.OperationName == "rpc.attempt") attempt.TrySetResult(activity);
            }
        };
        ActivitySource.AddActivityListener(listener);
        clock.Arm();
        var pending = proxy.Service.Add(41, caller.Token).AsTask();
        await wire.ReadAsync(4, 0, 1);
        Check(clock.Timers == 2, "Expected independent interceptor and attempt deadlines.");
        if (cause != "caller") clock.Advance(budget);
        if (cause != "deadline") caller.Cancel();
        if (cause == "caller")
            await ExpectAsync<OperationCanceledException>(() => pending.WaitAsync(ct), e => e.CancellationToken == caller.Token);
        else
            await ExpectAsync<SharpLinkException>(() => pending.WaitAsync(ct), e => e.Code == SharpLinkErrorCode.DeadlineExceeded);
        var span = await attempt.Task.WaitAsync(ct);
        var expected = cause == "caller" ? SharpLinkErrorCode.Cancelled : SharpLinkErrorCode.DeadlineExceeded;
        CheckFailureEvent(span, expected, "AwaitReply", cause == "caller" ? "caller" : "deadline",
            true, alternateStage: "Write");
        Check(Equals(span.GetTagItem("rpc.outcome"), cause == "caller" ? "cancelled" : "deadline"),
            "The attempt outcome disagreed with its failure event.");
    }

    [Test]
    [NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task InterceptorCanReplaceOrRethrowAnAcknowledgedDecodeFailure(bool replace)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        using var runtime = new SharpLinkRuntimeContextBuilder()
            .Configure(o => o.Compression.Providers.Add(new TestCompressionProvider())).Build();
        var pipe = "n5-decode-intercept-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe)
            .UseRuntimeContext(runtime).AllowAnonymous("api").Build();
        var handler = new ObservedRead();
        await using var service = await server.CreateServiceAsync<IObservedRead>(handler, Expose.On("api"), ct);
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("hub", pipe).AllowAnonymous("hub")
            .UseRuntimeContext(runtime).UseLimits(new() { MaxIdempotentAttempts = 3, MaxExpandedBytes = 1024 }).Build();
        var replacement = new InvalidOperationException("interceptor");
        SharpLinkException? original = null;
        await client.ReplaceInterceptorsAsync([SharpLinkInterceptorRegistration.Around<RpcEmptyRequest, byte[]>(
            async (request, _, next) =>
            {
                try { return await next.InvokeAsync(request); }
                catch (SharpLinkException error)
                {
                    original = error;
                    if (replace) throw replacement;
                    throw;
                }
            })], outbound: true, cancellationToken: ct);
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var proxy = (await client.OpenSessionAsync("hub", ct)).GetProxy<IObservedRead>();
        using var samples = new FailureSamples();
        await ExpectAsync<Exception>(() => proxy.Load(ct).AsTask(),
            error => replace ? ReferenceEquals(error, replacement) : ReferenceEquals(error, original));
        Check(handler.Executions == 1 && original?.Code == SharpLinkErrorCode.ResourceExhausted,
            "The interceptor did not see the single acknowledged decode failure.");
        const int detail = SharpLinkErrorDetails.ResourceExhausted.ServerDecodedBytes;
        CheckFailureEvent(samples.Attempts.Single(), SharpLinkErrorCode.ResourceExhausted, "Decode", "framework", false, detail);
        if (replace) CheckFailureEvent(samples.Calls.Single(), SharpLinkErrorCode.Internal, "Interceptor", "application", false);
        else CheckFailureEvent(samples.Calls.Single(), SharpLinkErrorCode.ResourceExhausted, "Decode", "framework", false, detail);
    }

    [Test]
    [NotInParallel]
    public async Task RejectedOutputItemBelongsToTheResponseInterceptor()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var pipe = "n5-item-intercept-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api").Build();
        await using var service = await server.CreateServiceAsync<INodeV5Counter>(new Counter(1), Expose.On("api"), ct);
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("hub", pipe).AllowAnonymous("hub").Build();
        var fault = new InvalidOperationException("rejected output");
        await client.ReplaceInterceptorsAsync(
            [SharpLinkInterceptorRegistration.ResponseMessages<int>((_, _) => throw fault)],
            outbound: true, cancellationToken: ct);
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var proxy = (await client.OpenSessionAsync("hub", ct)).GetProxy<INodeV5Counter>();
        using var samples = new FailureSamples();
        await using var reader = proxy.Count(5, ct).GetAsyncEnumerator(ct);
        await ExpectAsync<InvalidOperationException>(() => reader.MoveNextAsync().AsTask(), e => ReferenceEquals(e, fault));
        CheckFailureEvent(samples.Calls.Single(), SharpLinkErrorCode.Internal, "Interceptor", "application", true);
    }
}
