using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks.Sources;
using SharpLink.Client;
using SharpLink.Sdk;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.UnitTests.Client;

public class SharpLinkClientInterceptorDeadlineTests
{
    private static readonly RpcMethodDescriptor SMethod = new(
        ContractId: 1,
        MethodId: 2872,
        Kind: RpcMethodKind.Unary,
        HasResponsePayload: true,
        HasClientStreams: false,
        HasMethodTimeout: false,
        MethodTimeout: null);

    [Test]
    public async Task ShortCircuitShouldStillHonorFrozenLogicalInvocationDeadline()
    {
        var clock = new ManualTimeProvider();
        var transport = new TestClientTransportFactory();
        await using var client = ClientBuilderTestHelper.Build(
            transport,
            builder =>
            {
                builder.UseTimeProvider(clock);
                builder.UseRequestTimeout(TimeSpan.FromSeconds(5));
                builder.AddInterceptor(new AdvancingShortCircuitInterceptor(clock));
            });

        var failure = await CaptureSharpLinkException(
            InvokeUnary(client, SharpLinkClient.NStudyPreparedSite.Unprepared).AsTask());

        Ensure(failure.Code == SharpLinkErrorCode.DeadlineExceeded,
            "a short-circuit result returned after the frozen deadline must be rejected");
        Ensure(client.State == SharpLinkConnectionState.Created,
            "deadline validation of a short circuit must not establish a transport connection");
        Ensure(!await transport.Connection.TryWaitForSentPacket(
                ProtocolV2FrameType.Request, TimeSpan.FromMilliseconds(25)),
            "a short-circuit path must not emit a request");

        await VerifyPendingShortCircuitsAsync();
    }

    [Test]
    public async Task TelemetryStartShouldConsumeTheAlreadyFrozenLogicalDeadline()
    {
        var clock = new ManualTimeProvider();
        var transport = new TestClientTransportFactory();
        await using var client = ClientBuilderTestHelper.Build(
            transport,
            builder =>
            {
                builder.UseTimeProvider(clock);
                builder.UseRequestTimeout(TimeSpan.FromSeconds(5));
            });
        await client.ConnectAsync();
        var prepared = await ClientInvokerTestHelper.PrepareAsync(client, transport);

        var advanced = 0;
        var probeInvocation = new AsyncLocal<bool>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => ReferenceEquals(source, SharpLinkTelemetry.ClientActivitySource),
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) =>
                ActivitySamplingResult.AllDataAndRecorded,
            SampleUsingParentId = static (ref ActivityCreationOptions<string> _) =>
                ActivitySamplingResult.AllDataAndRecorded,
            ActivityStarted = _ =>
            {
                // ActivityListener is process-wide and Unit tests run concurrently. Restrict the
                // clock mutation to this invocation's async context so an unrelated client call
                // cannot consume the probe before this call freezes its deadline.
                if (probeInvocation.Value && Interlocked.Exchange(ref advanced, 1) == 0)
                    clock.AdvanceWithoutRunningTimers(TimeSpan.FromSeconds(3));
            }
        };
        ActivitySource.AddActivityListener(listener);

        probeInvocation.Value = true;
        var invocation = InvokeUnary(client, prepared).AsTask();
        probeInvocation.Value = false;
        var sent = await transport.Connection.WaitForSentFrame(ProtocolV2FrameType.Request);
        var budgetTicks = BinaryPrimitives.ReadInt64LittleEndian(
            sent.Payload.AsSpan(ProtocolV2Constants.RequestPrefixBytes, sizeof(long)));
        Ensure(Volatile.Read(ref advanced) == 1,
            "the targeted logical call must start client telemetry");
        Ensure(budgetTicks == TimeSpan.FromSeconds(2).Ticks,
            "telemetry callbacks must consume the deadline frozen at logical invocation entry");

        await transport.Connection.InjectInt32ResponseAsync(unchecked((long)sent.Header.RequestId), 42);
        Ensure(await invocation == 42, "telemetry-frozen response");
    }

    [Test]
    public async Task ShortCircuitStreamPendingMoveNextShouldBeInterruptedAtFrozenDeadline()
    {
        var clock = new ManualTimeProvider();
        var transport = new TestClientTransportFactory();
        await using var client = ClientBuilderTestHelper.Build(
            transport,
            builder =>
            {
                builder.UseTimeProvider(clock);
                builder.AddInterceptor(new BlockingStreamShortCircuitInterceptor());
            });

        var channel = (SharpLinkClient)client;
        var request = default(RpcEmptyRequest);
        var method = new RpcMethodDescriptor(
            ContractId: 1,
            MethodId: 2873,
            Kind: RpcMethodKind.ServerStreaming,
            HasResponsePayload: true,
            HasClientStreams: false,
            HasMethodTimeout: true,
            MethodTimeout: TimeSpan.FromSeconds(5));
        var stream = SharpLinkModuleRpcChannel.InvokeServerStreamingDeferred(
            channel, null,
            method,
            in request,
            RpcEmptyRequestCodec.Instance,
            channel.RuntimeContext.Codecs.GetCodec<int>(),
            metadata: null,
            cancellationToken: default,
            SharpLinkClient.NStudyPreparedSite.Unprepared);
        await using var enumerator = stream.GetAsyncEnumerator();
        var moveNext = enumerator.MoveNextAsync().AsTask();
        await Task.Yield();
        Ensure(!moveNext.IsCompleted, "the short-circuited local MoveNext should initially be pending");

        clock.Advance(TimeSpan.FromSeconds(5));
        var failure = await CaptureSharpLinkException(moveNext);

        Ensure(failure.Code == SharpLinkErrorCode.DeadlineExceeded,
            "the frozen deadline must interrupt an in-flight local MoveNext");
        Ensure(!await transport.Connection.TryWaitForSentPacket(
                ProtocolV2FrameType.Request, TimeSpan.FromMilliseconds(25)),
            "a local short-circuited stream must not emit a network request");
    }

    [Test]
    public async Task InterceptorDelayBeforeNextShouldReduceEmittedTimeBudget()
    {
        var clock = new ManualTimeProvider();
        var transport = new TestClientTransportFactory();
        await using var client = ClientBuilderTestHelper.Build(
            transport,
            builder =>
            {
                builder.UseTimeProvider(clock);
                builder.UseRequestTimeout(TimeSpan.FromSeconds(5));
                builder.AddInterceptor(new AdvanceThenNextInterceptor(clock));
            });
        await client.ConnectAsync();

        var prepared = await ClientInvokerTestHelper.PrepareAsync(client, transport);
        var invocation = InvokeUnary(client, prepared).AsTask();
        var sent = await transport.Connection.WaitForSentFrame(ProtocolV2FrameType.Request);
        var budgetTicks = BinaryPrimitives.ReadInt64LittleEndian(
            sent.Payload.AsSpan(ProtocolV2Constants.RequestPrefixBytes, sizeof(long)));
        Ensure(budgetTicks == TimeSpan.FromSeconds(2).Ticks,
            "the terminal invoker must reuse the pre-interceptor RpcDeadline");

        await transport.Connection.InjectInt32ResponseAsync(unchecked((long)sent.Header.RequestId), 42);
        Ensure(await invocation == 42, "intercepted response");
    }

    private static async Task VerifyPendingShortCircuitsAsync()
    {
        // Both Task-backed and single-consumption ValueTaskSource-backed short
        // circuits. Test source success/fault/cancel before the deadline, after
        // the real timer wins, and exactly at the clock boundary without a timer tick.
        foreach (var sourceBacked in new[] { false, true })
        foreach (var schedule in new[] { 0, 1, 2 })
        foreach (var outcome in new[] { 0, 1, 2 })
        {
            var clock = new ManualTimeProvider();
            var transport = new TestClientTransportFactory();
            var interceptor = new PendingShortCircuitInterceptor(sourceBacked);
            using var cancellation = new CancellationTokenSource();
            var expectedError = new InvalidOperationException("interceptor source fault");
            await using var client = ClientBuilderTestHelper.Build(transport, builder =>
            {
                builder.UseTimeProvider(clock);
                builder.UseRequestTimeout(TimeSpan.FromSeconds(5));
                builder.AddInterceptor(interceptor);
            });
            var invocation = InvokeUnary(client, SharpLinkClient.NStudyPreparedSite.Unprepared).AsTask();
            var published = false;
            try
            {
                Ensure(!invocation.IsCompleted && interceptor.Calls == 1,
                    "the short-circuit source must actually be pending");
                if (schedule == 1)
                {
                    clock.Advance(TimeSpan.FromSeconds(5));
                    var timeout = await CaptureSharpLinkException(invocation.WaitAsync(TimeSpan.FromSeconds(5)));
                    Ensure(timeout.Code == SharpLinkErrorCode.DeadlineExceeded,
                        "the logical deadline must finish while the source is still pending");
                    Ensure(!interceptor.IsPublished && interceptor.Consumptions == 0,
                        "deadline must not cancel or consume the physical source prematurely");
                }
                else if (schedule == 2)
                    clock.AdvanceWithoutRunningTimers(TimeSpan.FromSeconds(5));

                if (outcome == 2)
                    cancellation.Cancel();
                interceptor.Publish(outcome, expectedError, cancellation.Token);
                published = true;

                int? value = null;
                Exception? error = null;
                try { value = await invocation.WaitAsync(TimeSpan.FromSeconds(5)); }
                catch (Exception exception) { error = exception; }
                if (schedule != 0)
                    Ensure(error is SharpLinkException { Code: SharpLinkErrorCode.DeadlineExceeded },
                        "late source outcome must not replace the frozen deadline");
                else if (outcome == 0)
                    Ensure(value == 73 && error is null, "source success before deadline");
                else if (outcome == 1)
                    Ensure(ReferenceEquals(error, expectedError), "source fault identity before deadline");
                else
                    Ensure(error is OperationCanceledException canceled &&
                        canceled.CancellationToken == cancellation.Token,
                        "source cancellation must preserve its original token");

                if (sourceBacked)
                {
                    await interceptor.Consumed.WaitAsync(TimeSpan.FromSeconds(5));
                    Ensure(interceptor.Consumptions == 1,
                        "source-backed invocation has exactly one physical result consumer");
                }
                Ensure(((ISharpLinkClientDrainInspector)client).ActiveCallCount == 0,
                    "logical invocation count is balanced");
                Ensure(client.State == SharpLinkConnectionState.Created,
                    "short circuit must not create a transport connection");
            }
            finally
            {
                if (!published)
                    interceptor.Publish(0, expectedError, default);
            }
        }
    }

    private sealed class PendingShortCircuitInterceptor(bool sourceBacked) :
        ISharpLinkClientInterceptor, IValueTaskSource<SharpLinkClientInvocationResult>
    {
        private readonly TaskCompletionSource<SharpLinkClientInvocationResult> _task =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _consumed =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private ManualResetValueTaskSourceCore<SharpLinkClientInvocationResult> _source =
            new() { RunContinuationsAsynchronously = true };
        private int _calls;
        private int _consumptions;
        private int _published;

        internal int Calls => Volatile.Read(ref _calls);
        internal int Consumptions => Volatile.Read(ref _consumptions);
        internal bool IsPublished => Volatile.Read(ref _published) != 0;
        internal Task Consumed => _consumed.Task;

        public ValueTask<SharpLinkClientInvocationResult> InvokeAsync(
            SharpLinkClientInvocationContext context, SharpLinkClientInvocationDelegate next)
        {
            Interlocked.Increment(ref _calls);
            return sourceBacked ? new(this, _source.Version) : new(_task.Task);
        }

        internal void Publish(int outcome, Exception fault, CancellationToken token)
        {
            if (Interlocked.Exchange(ref _published, 1) != 0)
                throw new InvalidOperationException("source already published");
            var value = new SharpLinkClientInvocationResult(73);
            if (sourceBacked)
            {
                if (outcome == 0) _source.SetResult(value);
                else _source.SetException(outcome == 1 ? fault : new OperationCanceledException(token));
            }
            else if (outcome == 0) _task.SetResult(value);
            else if (outcome == 1) _task.SetException(fault);
            else _task.SetCanceled(token);
        }

        public SharpLinkClientInvocationResult GetResult(short token)
        {
            if (Interlocked.Increment(ref _consumptions) != 1)
                throw new InvalidOperationException("source consumed twice");
            try { return _source.GetResult(token); }
            finally { _consumed.TrySetResult(); }
        }

        public ValueTaskSourceStatus GetStatus(short token) => _source.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token,
            ValueTaskSourceOnCompletedFlags flags) =>
            _source.OnCompleted(continuation, state, token, flags);
    }

    private static ValueTask<int> InvokeUnary(SharpLinkClient client, SharpLinkClient.NStudyPreparedSite prepared)
    {
        var channel = (SharpLinkClient)client;
        var request = default(RpcEmptyRequest);
        return channel.InvokeUnary(
            SMethod,
            in request,
            RpcEmptyRequestCodec.Instance,
            channel.RuntimeContext.Codecs.GetCodec<int>(),
            metadata: null,
            cancellationToken: default,
            prepared);
    }

    private static async Task<SharpLinkException> CaptureSharpLinkException(Task task)
    {
        try
        {
            await task;
            throw new Exception("expected SharpLinkException");
        }
        catch (SharpLinkException exception)
        {
            return exception;
        }
    }

    private sealed class BlockingStreamShortCircuitInterceptor : ISharpLinkClientInterceptor
    {
        public ValueTask<SharpLinkClientInvocationResult> InvokeAsync(
            SharpLinkClientInvocationContext context,
            SharpLinkClientInvocationDelegate next)
            => ValueTask.FromResult(new SharpLinkClientInvocationResult(BlockForever()));

        private static async IAsyncEnumerable<int> BlockForever(
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            yield break;
        }
    }

    private sealed class AdvancingShortCircuitInterceptor(ManualTimeProvider clock)
        : ISharpLinkClientInterceptor
    {
        public ValueTask<SharpLinkClientInvocationResult> InvokeAsync(
            SharpLinkClientInvocationContext context,
            SharpLinkClientInvocationDelegate next)
        {
            clock.Advance(TimeSpan.FromSeconds(6));
            return ValueTask.FromResult(new SharpLinkClientInvocationResult(42));
        }
    }

    private sealed class AdvanceThenNextInterceptor(ManualTimeProvider clock)
        : ISharpLinkClientInterceptor
    {
        public ValueTask<SharpLinkClientInvocationResult> InvokeAsync(
            SharpLinkClientInvocationContext context,
            SharpLinkClientInvocationDelegate next)
        {
            clock.Advance(TimeSpan.FromSeconds(3));
            return next(context);
        }
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new Exception(message);
    }
}
