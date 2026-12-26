using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;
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
        var first = new TaskCompletionSource<LeaseResult>();
        var original = Observe(client, first.Task);
        var oldAwaiter = original.GetAwaiter();
        ExpectInvalid(() => oldAwaiter.GetResult());
        first.SetResult(new(10));
        Ensure((await original).Value == 10 && LogicalCalls(client) == 0, "only a completed result retires its observer");

        var second = new TaskCompletionSource<LeaseResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var current = Observe(client, second.Task);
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
        => VerifyDirectAndObservedAsync(VerifyRetryContextAsync);

    private static async Task VerifyRetryContextAsync()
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
        var result = ClientInvokerTestHelper.InvokeIdempotentUnaryAsync(client, site).AsTask();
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

    private static async Task VerifyDirectAndObservedAsync(Func<Task> verify)
    {
        // The attempts counter alone does not enable logical call observation.
        await verify();
        using var meter = new MeterListener
        {
            InstrumentPublished = static (instrument, owner) =>
            {
                if (ReferenceEquals(instrument.Meter, SharpLinkTelemetry.Meter) &&
                    instrument.Name == "sharplink.calls.started")
                    owner.EnableMeasurementEvents(instrument);
            }
        };
        meter.SetMeasurementEventCallback<long>(static (_, _, _, _) => { });
        meter.Start();
        Ensure(SharpLinkTelemetry.ClientCallsEnabled, "the second run must observe logical calls");
        await verify();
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
        => VerifyDirectAndObservedAsync(VerifyReentrantListenerAsync);

    private static async Task VerifyReentrantListenerAsync()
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

        var result = ClientInvokerTestHelper.InvokeIdempotentUnaryAsync(client, site).AsTask();
        Ensure(ambient.Value == "caller", "synchronous meter callbacks must not mutate the caller context");
        var request = await transport.Connection.WaitForSentPacket(ProtocolV2FrameType.Request)
            .WaitAsync(TimeSpan.FromSeconds(5));
        await transport.Connection.InjectInt32ResponseAsync(unchecked((long)request.RequestId), 12);
        Ensure(await result.WaitAsync(TimeSpan.FromSeconds(5)) == 12, "first attempt response");
        Ensure(counted == 1 && stopped == 1, "the first attempt is counted and traced once");
    }
}
