using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks.Sources;
using SharpLink.Client;
using SharpLink.UnitTests.Runtime;
using static SharpLink.UnitTests.Client.SharpLinkClientRetrySharedSupport;

namespace SharpLink.UnitTests.Client;

public sealed class UnaryCompletionObserverTests
{
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_activeLogicalInvocations")]
    private static extern ref int LogicalCalls(SharpLinkClient client);

    // Keep unrelated int RPCs from renting the observer between the two calls.
    private readonly record struct LeaseResult(int Value);

    private static ValueTask<T> Observe<T>(SharpLinkClient client, Task<T> source)
    {
        Interlocked.Increment(ref LogicalCalls(client));
        return UnaryCompletionObserver<T>.ObserveLogical(new(source), client, consumeCompleted: true);
    }

    [Test]
    public async Task InvalidConsumptionAndDuplicateRegistrationShouldLeaveTheCurrentObserverIntact()
    {
        await using var client = ClientBuilderTestHelper.Build(new TestClientTransportFactory());
        var first = new InlineSource<LeaseResult>();
        Interlocked.Increment(ref LogicalCalls(client));
        var original = UnaryCompletionObserver<LeaseResult>.ObserveLogical(first.Task, client, consumeCompleted: true);
        var owner = typeof(ValueTask<LeaseResult>).GetField("_obj", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var originalOwner = owner.GetValue(original);
        var oldAwaiter = original.GetAwaiter();
        ExpectInvalid(() => oldAwaiter.GetResult());
        first.SetResult(new(10));
        Ensure((await original).Value == 10 && LogicalCalls(client) == 0, "only a completed result retires its observer");

        var second = new TaskCompletionSource<LeaseResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var current = Observe(client, second.Task);
        Ensure(originalOwner is UnaryCompletionSource<LeaseResult, UnaryCompletionObserver<LeaseResult>> &&
            ReferenceEquals(originalOwner, owner.GetValue(current)), "the stale token must target the same rented observer");
        var currentAwaiter = current.GetAwaiter();
        var completion = current.AsTask();
        ExpectInvalid(() => oldAwaiter.GetResult());
        ExpectInvalid(() => currentAwaiter.UnsafeOnCompleted(static () => { }));
        Ensure(!completion.IsCompleted && LogicalCalls(client) == 1, "invalid access must not release the new call");
        second.SetResult(new(20));
        Ensure((await completion.WaitAsync(TimeSpan.FromSeconds(5))).Value == 20 && LogicalCalls(client) == 0,
            "the sole valid registration still receives the new result");

        static void ExpectInvalid(Action action)
        {
            try { action(); }
            catch (InvalidOperationException) { return; }
            throw new Exception("Invalid observer access was accepted.");
        }
    }

    // Drive the registered continuation directly on the producer's stack and context.
    private sealed class InlineSource<T> : IValueTaskSource<T>
    {
        private ManualResetValueTaskSourceCore<T> _core;
        private Action<object?>? _continuation;
        private object? _state;
        internal ValueTask<T> Task => new(this, _core.Version);

        internal void SetResult(T value)
        {
            _core.SetResult(value);
            _continuation!(_state);
        }

        public T GetResult(short token) => _core.GetResult(token);
        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            Ensure(token == _core.Version && _continuation is null && flags == ValueTaskSourceOnCompletedFlags.None,
                "the observer must own the only registration and dispatch its context");
            _continuation = continuation;
            _state = state;
        }
    }

    private sealed class CompletionClock(AsyncLocal<string?> ambient) : TimeProvider
    {
        internal string? Seen;
        public override long GetTimestamp()
        {
            Seen = ambient.Value;
            ambient.Value = "clock";
            return 0;
        }
    }

    [Test]
    [NotInParallel]
    public async Task SuppressedFlowShouldIsolateInlineMeterAndFirstAttemptCallbacks()
    {
        await using var client = ClientBuilderTestHelper.Build(new TestClientTransportFactory());
        var ambient = new AsyncLocal<string?>();
        string? meterSeen = null;
        using var meter = new MeterListener
        {
            InstrumentPublished = static (instrument, owner) =>
            {
                if (ReferenceEquals(instrument.Meter, SharpLinkTelemetry.Meter) &&
                    instrument.Name == "sharplink.calls.completed")
                    owner.EnableMeasurementEvents(instrument);
            }
        };
        meter.SetMeasurementEventCallback<long>((_, _, _, _) =>
        {
            meterSeen = ambient.Value;
            ambient.Value = "meter";
        });
        meter.Start();

        var clock = new CompletionClock(ambient);
        var control = new SharpLinkClient.ResolvedCallControl(
            RpcDeadline.FromTimestamp(1), null, null, TimeProvider: clock);
        var attempt = new SharpLinkClient.FirstUnaryAttempt<RpcEmptyRequest, int>(
            client, ClientInvokerTestHelper.SIdempotentUnaryMethod, default, RpcEmptyRequestCodec.Instance,
            client.RuntimeContext.Codecs.GetCodec<int>(), control, null, default);
        var observed = new InlineSource<int>();
        var physical = new InlineSource<int>();
        ValueTask<int> call, first;
        ambient.Value = "launch";
        using (ExecutionContext.SuppressFlow())
        {
            Interlocked.Increment(ref LogicalCalls(client));
            var scope = SharpLinkTelemetry.CallScope.Start("client", ClientInvokerTestHelper.SIdempotentUnaryMethod, null);
            call = UnaryCompletionObserver<int>.Observe(observed.Task, scope, client);
            first = UnaryCompletionSource<int, SharpLinkClient.FirstUnaryAttempt<RpcEmptyRequest, int>>.Attach(
                physical.Task, attempt, logicalOwner: null);
        }

        ambient.Value = "producer";
        observed.SetResult(41);
        var afterMeter = ambient.Value;
        ambient.Value = "physical";
        physical.SetResult(42);
        var afterClock = ambient.Value;
        Ensure(call.IsCompletedSuccessfully && first.IsCompletedSuccessfully &&
            meterSeen == "producer" && afterMeter == "producer" && clock.Seen == "physical" && afterClock == "physical",
            $"inline callbacks must preserve producer context (meter {meterSeen}/{afterMeter}, clock {clock.Seen}/{afterClock})");
        Ensure(await call == 41 && await first == 42 && LogicalCalls(client) == 0,
            "both inline completions retain their results and release the sole logical owner");
    }

    [Test]
    public async Task CompletedAndSuspendedObserversShouldPreserveOriginalCancellation()
    {
        await using var client = ClientBuilderTestHelper.Build(new TestClientTransportFactory());
        using var live = new CancellationTokenSource();
        foreach (var token in new[] { default, live.Token, new CancellationToken(canceled: true) })
            foreach (var suspend in new[] { false, true })
            {
                var failure = new OperationCanceledException(token);
                var source = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                if (!suspend)
                    source.SetException(failure);
                var invocation = Observe(client, source.Task);
                if (suspend)
                    source.SetException(failure);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                while (!invocation.IsCompleted)
                    await Task.Delay(1, timeout.Token);
                Ensure(invocation.IsCanceled && LogicalCalls(client) == 0,
                    "cancellation and logical release must be published before consumption");
                try
                {
                    await invocation;
                    throw new Exception("expected original cancellation");
                }
                catch (OperationCanceledException actual) when (ReferenceEquals(actual, failure)) { }
            }
    }

    [Test]
    [NotInParallel]
    public Task FirstRetryShouldRunInTheInvocationExecutionContext()
        => VerifyRetryPathsAsync(VerifyRetryContextAsync);

    private static async Task VerifyRetryContextAsync(RetryPath path)
    {
        var ambient = new AsyncLocal<string?>();
        var policy = new AmbientPolicy(ambient);
        var transport = new TestClientTransportFactory();
        await using var client = ClientBuilderTestHelper.Build(transport, builder =>
        {
            ConfigureRetry(builder, RetryOptions(2, TimeSpan.Zero));
            builder.UseRetry(policy);
        });
        await client.ConnectAsync();
        var site = await ClientInvokerTestHelper.PrepareAsync(client, transport);
        ambient.Value = "caller";
        var result = InvokeRetry(client, site, path, SharpLinkTelemetryDetailMode.Basic).AsTask();
        ambient.Value = "outside";
        var first = await transport.Connection.WaitForSentPacket(ProtocolV2FrameType.Request)
            .WaitAsync(TimeSpan.FromSeconds(5));
        await InjectErrorAsync(transport, first, SharpLinkErrorCode.Unavailable);
        var second = await transport.Connection.WaitForSentPacket(ProtocolV2FrameType.Request)
            .WaitAsync(TimeSpan.FromSeconds(5));
        await transport.Connection.InjectInt32ResponseAsync(unchecked((long)second.RequestId), 27);
        Ensure(await result.WaitAsync(TimeSpan.FromSeconds(5)) == 27 && LogicalCalls(client) == 0,
            "the retry publishes its own response and releases the call");
        Ensure(policy.Seen == "caller" && ambient.Value == "outside", "retry observes only its invocation context");
    }

    private enum RetryPath { Direct, FirstAttempt, Observed }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "InvokeDirectUnaryRetryAndCompleteAsync")]
    private static extern ValueTask<TResponse> InvokeDirect<TRequest, TResponse>(
        SharpLinkClient client, in RpcMethodDescriptor method, in TRequest request,
        IRpcCodec<TRequest> requestCodec, IRpcCodec<TResponse> responseCodec,
        in SharpLinkClient.ResolvedCallControl control, CancellationToken cancellationToken);

    private static ValueTask<int> InvokeRetry(SharpLinkClient client, SharpLinkClient.PreparedBindingSite site,
        RetryPath path, SharpLinkTelemetryDetailMode detail)
    {
        if (path == RetryPath.Observed)
            return ClientInvokerTestHelper.InvokeIdempotentUnaryAsync(client, site);

        // Probe each launch directly. Process-wide listeners can otherwise route both runs
        // through the same loop. Basic detail keeps the policy probe on the suspended first
        // attempt, while Detailed exercises its listener check after the counter callback.
        var method = ClientInvokerTestHelper.SIdempotentUnaryMethod;
        var control = client.ResolveCallControlForInvocation(
            method, null, true, client.CaptureInterceptorGenerationForInvocation()) with
        { PreparedSite = site, TelemetryDetailMode = detail };
        var codec = client.RuntimeContext.Codecs.GetCodec<int>();
        Interlocked.Increment(ref LogicalCalls(client));
        if (path == RetryPath.Direct)
            return InvokeDirect(client, method, default(RpcEmptyRequest), RpcEmptyRequestCodec.Instance, codec,
                control, default);

        var attempt = new SharpLinkClient.FirstUnaryAttempt<RpcEmptyRequest, int>(
            client, method, default, RpcEmptyRequestCodec.Instance, codec, control, null, default);
        var invocation = attempt.StartAsync().GetAwaiter().GetResult();
        return UnaryCompletionObserver<int>.Observe(invocation, default, client);
    }

    private static async Task VerifyRetryPathsAsync(Func<RetryPath, Task> verify)
    {
        await verify(RetryPath.Direct);
        await verify(RetryPath.FirstAttempt);
        var started = 0;
        using var meter = new MeterListener
        {
            InstrumentPublished = static (instrument, owner) =>
            {
                if (ReferenceEquals(instrument.Meter, SharpLinkTelemetry.Meter) &&
                    instrument.Name == "sharplink.calls.started")
                    owner.EnableMeasurementEvents(instrument);
            }
        };
        meter.SetMeasurementEventCallback<long>((_, _, _, _) => Interlocked.Increment(ref started));
        meter.Start();
        await verify(RetryPath.Observed);
        Ensure(started == 1, "the end-to-end call must publish exactly one logical start");
    }

    private sealed class AmbientPolicy(AsyncLocal<string?> ambient) : ISharpLinkRetryPolicy
    {
        internal string? Seen;
        public SharpLinkRetryDecision Evaluate(in SharpLinkRetryContext context)
        {
            Seen = ambient.Value;
            ambient.Value = "policy";
            return new(true, TimeSpan.Zero);
        }
    }

    [Test]
    [NotInParallel]
    public Task ListenerAddedByAttemptCounterShouldStillObserveTheFirstAttempt()
        => VerifyRetryPathsAsync(VerifyReentrantListenerAsync);

    private static async Task VerifyReentrantListenerAsync(RetryPath path)
    {
        var transport = new TestClientTransportFactory();
        await using var client = ClientBuilderTestHelper.Build(transport,
            builder => ConfigureRetry(builder, RetryOptions(2, TimeSpan.Zero)));
        await client.ConnectAsync();
        var site = await ClientInvokerTestHelper.PrepareAsync(client, transport);
        var ambient = new AsyncLocal<string?> { Value = "caller" };
        var counted = 0;
        var stopped = 0;
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => ReferenceEquals(source, SharpLinkTelemetry.ClientActivitySource),
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            SampleUsingParentId = static (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (activity.OperationName == "sharplink.rpc.attempt")
                    Interlocked.Increment(ref stopped);
            }
        };
        using var meter = new MeterListener
        {
            InstrumentPublished = static (instrument, owner) =>
            {
                if (ReferenceEquals(instrument.Meter, SharpLinkTelemetry.Meter) &&
                    instrument.Name == "sharplink.client.attempts")
                    owner.EnableMeasurementEvents(instrument);
            }
        };
        meter.SetMeasurementEventCallback<long>((_, _, _, _) =>
        {
            ambient.Value = "attempt";
            if (Interlocked.Increment(ref counted) == 1)
                ActivitySource.AddActivityListener(listener);
        });
        meter.Start();

        var result = InvokeRetry(client, site, path, SharpLinkTelemetryDetailMode.Detailed).AsTask();
        Ensure(ambient.Value == "caller", "synchronous meter callbacks must not mutate the caller context");
        var request = await transport.Connection.WaitForSentPacket(ProtocolV2FrameType.Request)
            .WaitAsync(TimeSpan.FromSeconds(5));
        await transport.Connection.InjectInt32ResponseAsync(unchecked((long)request.RequestId), 12);
        Ensure(await result.WaitAsync(TimeSpan.FromSeconds(5)) == 12, "first attempt response");
        Ensure(counted == 1 && stopped == 1, "the first attempt is counted and traced once");
    }
}
