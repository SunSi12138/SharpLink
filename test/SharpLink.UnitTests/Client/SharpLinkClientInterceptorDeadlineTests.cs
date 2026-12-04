using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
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

        await VerifyPendingShortCircuitsAsync(systemClock: false);
        await VerifyPendingShortCircuitsAsync(systemClock: true);
        await VerifyDirectRaceBoundaryAsync();
        await VerifyUntimedShortCircuitsAsync();
        await VerifyRacePoolAsync();
        await VerifyDeferredTimerDisposalAsync();
        VerifyRacePoolCapacity();
        await VerifySharedDeadlineSchedulerAsync();
        await VerifyStaleSharedDeadlineNotificationAsync();
        await VerifySharedSchedulerOverflowAsync();
        await VerifyPooledDeadlineObserverAsync();
        await VerifyTypedChainPoolingBoundariesAsync();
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

    private static async Task VerifyPendingShortCircuitsAsync(bool systemClock)
    {
        // Keep the custom-provider regression, and exercise the actual system
        // clock production route with both Task and source-backed invocations.
        // The deterministic exact-boundary tests also exercise the direct owner.
        var schedules = systemClock ? new[] { 0, 1 } : new[] { 0, 1, 2 };
        foreach (var sourceBacked in new[] { false, true })
        {
            foreach (var schedule in schedules)
            {
                foreach (var outcome in new[] { 0, 1, 2 })
                {
                    var clock = new ManualTimeProvider();
                    var transport = new TestClientTransportFactory();
                    var interceptor = new PendingShortCircuitInterceptor(sourceBacked);
                    using var cancellation = new CancellationTokenSource();
                    var expectedError = new InvalidOperationException("interceptor source fault");
                    await using var client = ClientBuilderTestHelper.Build(transport, builder =>
                    {
                        builder.UseTimeProvider(systemClock ? TimeProvider.System : clock);
                        builder.UseRequestTimeout(systemClock
                            ? TimeSpan.FromSeconds(schedule == 1 ? 2 : 30)
                            : TimeSpan.FromSeconds(5));
                        builder.AddInterceptor(interceptor);
                    });
                    var invocation = InvokeUnary(client, SharpLinkClient.NStudyPreparedSite.Unprepared).AsTask();
                    var published = false;
                    try
                    {
                        Ensure(interceptor.Calls == 1 && !interceptor.IsPublished,
                            "the short-circuit source must actually be pending");
                        if (!systemClock || schedule != 1)
                            Ensure(!invocation.IsCompleted, "the logical invocation must initially be pending");

                        if (schedule == 1)
                        {
                            if (!systemClock)
                                clock.Advance(TimeSpan.FromSeconds(5));
                            var timeout = await CaptureSharpLinkException(invocation.WaitAsync(TimeSpan.FromSeconds(10)));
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
        }
    }

    private static async Task VerifyDirectRaceBoundaryAsync()
    {
        foreach (var sourceBacked in new[] { false, true })
        {
            foreach (var outcome in new[] { 0, 1, 2 })
            {
                var clock = new ManualTimeProvider();
                var interceptor = new PendingShortCircuitInterceptor(sourceBacked);
                using var cancellation = new CancellationTokenSource();
                using var race = new UnaryInterceptorDeadlineRace(
                    interceptor.CreateInvocation(), RpcDeadline.Create(TimeSpan.FromSeconds(5), clock), clock);
                var ready = race.WaitForReadyAsync().AsTask();
                Ensure(!ready.IsCompleted, "the direct owner is waiting for the source or timer");
                clock.AdvanceWithoutRunningTimers(TimeSpan.FromSeconds(5));
                cancellation.Cancel();
                interceptor.Publish(outcome, new InvalidOperationException("exact-boundary fault"), cancellation.Token);
                await ready.WaitAsync(TimeSpan.FromSeconds(5));
                Ensure(!race.TryClaim(out _), "the absolute deadline wins even before its timer callback");
                race.Dispose();
                Ensure(clock.ActiveTimerCount == 0, "the direct owner releases its timer");
                if (sourceBacked)
                {
                    await interceptor.Consumed.WaitAsync(TimeSpan.FromSeconds(5));
                    Ensure(interceptor.Consumptions == 1, "the direct owner consumes its original source once");
                }
            }
        }
    }

    private static async Task VerifyUntimedShortCircuitsAsync()
    {
        var clock = new ManualTimeProvider();
        foreach (var outcome in new[] { 0, 1, 2 })
        {
            var transport = new TestClientTransportFactory();
            var interceptor = new PendingShortCircuitInterceptor(sourceBacked: true);
            using var cancellation = new CancellationTokenSource();
            var expected = new InvalidOperationException("untimed source fault");
            await using var client = ClientBuilderTestHelper.Build(transport, builder =>
            {
                builder.UseTimeProvider(clock);
                builder.DisableRequestTimeout();
                builder.AddInterceptor(interceptor);
            });
            var invocation = InvokeUnary(client, SharpLinkClient.NStudyPreparedSite.Unprepared).AsTask();
            var published = false;
            try
            {
                Ensure(!invocation.IsCompleted && interceptor.Calls == 1 && clock.ActiveTimerCount == 0,
                    "the untimed interceptor must suspend without owning a deadline timer");
                clock.Advance(TimeSpan.FromHours(1));
                Ensure(!invocation.IsCompleted, "untimed calls must not enter deadline arbitration");
                cancellation.Cancel();
                interceptor.Publish(outcome, expected, cancellation.Token);
                published = true;

                Exception? error = null;
                int? value = null;
                try { value = await invocation.WaitAsync(TimeSpan.FromSeconds(5)); }
                catch (Exception exception) { error = exception; }
                Ensure(outcome switch
                {
                    0 => value == 73 && error is null,
                    1 => ReferenceEquals(error, expected),
                    _ => error is OperationCanceledException canceled &&
                        canceled.CancellationToken == cancellation.Token,
                }, "untimed source result, fault or cancellation must be preserved");
                Ensure(interceptor.Consumptions == 1 && clock.ActiveTimerCount == 0 &&
                    ((ISharpLinkClientDrainInspector)client).ActiveCallCount == 0,
                    "the original untimed source is consumed once and logically drained");
            }
            finally
            {
                if (!published)
                    interceptor.Publish(0, expected, default);
            }
        }
    }

    private static async Task VerifyRacePoolAsync()
    {
        var clock = new ManualTimeProvider();
        var pool = new UnaryInterceptorDeadlineRace.RetainedPool(clock);
        var firstSource = new PendingShortCircuitInterceptor(sourceBacked: true);
        var first = pool.Rent(firstSource.CreateInvocation(), RpcDeadline.Create(TimeSpan.FromSeconds(5), clock));
        var firstReady = first.WaitForReadyAsync();
        Ensure(!firstReady.IsCompleted, "the original source must suspend");
        firstSource.Publish(0, new InvalidOperationException(), default, value: 71);
        await firstReady.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Ensure(first.TryClaim(out var firstResult) && firstResult.GetValue<int>() == 71,
            "the first physical result must be consumed before successful claim");
        first.Dispose();
        Ensure(firstSource.Consumptions == 1 && clock.ActiveTimerCount == 0,
            "successful return drains the original source and timer");

        var lateSource = new PendingShortCircuitInterceptor(sourceBacked: true);
        var late = pool.Rent(lateSource.CreateInvocation(), RpcDeadline.Create(TimeSpan.FromSeconds(10), clock));
        Ensure(ReferenceEquals(first, late), "a successfully drained owner should be reused");
        var lateReady = late.WaitForReadyAsync();
        clock.Advance(TimeSpan.FromSeconds(5));
        Ensure(!lateReady.IsCompleted, "the previous deadline must not complete a new lease");
        clock.Advance(TimeSpan.FromSeconds(5));
        await lateReady.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Ensure(!late.TryClaim(out _) && lateSource.Consumptions == 0,
            "deadline completes logically without consuming the pending source");
        late.Dispose();

        var nextSource = new PendingShortCircuitInterceptor(sourceBacked: true);
        var next = pool.Rent(nextSource.CreateInvocation(), RpcDeadline.Create(TimeSpan.FromSeconds(5), clock));
        Ensure(!ReferenceEquals(late, next), "an expired owner with pending source must not be retained");
        var nextReady = next.WaitForReadyAsync();
        lateSource.Publish(1, new InvalidOperationException("late fault"), default);
        await lateSource.Consumed.WaitAsync(TimeSpan.FromSeconds(5));
        Ensure(lateSource.Consumptions == 1 && !nextReady.IsCompleted,
            "late source fault is consumed once and cannot complete the next owner");
        nextSource.Publish(0, new InvalidOperationException(), default, value: 79);
        await nextReady.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Ensure(next.TryClaim(out var nextResult) && nextResult.GetValue<int>() == 79,
            "a subsequent lease receives only its own source result");
        next.Dispose();

        // Error and cancellation claims are not eligible for retention.
        foreach (var outcome in new[] { 1, 2 })
        {
            var failingPool = new UnaryInterceptorDeadlineRace.RetainedPool(clock);
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            var expected = new InvalidOperationException("source failure");
            var failingSource = new PendingShortCircuitInterceptor(sourceBacked: true);
            var failed = failingPool.Rent(failingSource.CreateInvocation(),
                RpcDeadline.Create(TimeSpan.FromSeconds(5), clock));
            var ready = failed.WaitForReadyAsync();
            failingSource.Publish(outcome, expected, cancellation.Token);
            await ready.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Exception? error = null;
            try { _ = failed.TryClaim(out _); }
            catch (Exception exception) { error = exception; }
            Ensure(outcome == 1 ? ReferenceEquals(error, expected) :
                error is OperationCanceledException canceled && canceled.CancellationToken == cancellation.Token,
                "a source failure or cancellation preserves original identity");
            failed.Dispose();
            var following = failingPool.Rent(new ValueTask<SharpLinkClientInvocationResult>(
                new SharpLinkClientInvocationResult(81)), RpcDeadline.Create(TimeSpan.FromSeconds(5), clock));
            Ensure(!ReferenceEquals(failed, following), "error and cancellation owners are one-shot");
            await following.WaitForReadyAsync();
            Ensure(following.TryClaim(out var value) && value.GetValue<int>() == 81,
                "a following call does not inherit the previous error");
            following.Dispose();
        }
        Ensure(clock.ActiveTimerCount == 0, "all previous timer owners are disposed");
    }

    private static async Task VerifyDeferredTimerDisposalAsync()
    {
        // Simulate the System timer's DisposeAsync returning an incomplete
        // quiescence receipt because a callback is already queued. The first
        // owner must remain permanently excluded from the pool.
        var clock = new DeferredDisposalProvider();
        var pool = new UnaryInterceptorDeadlineRace.RetainedPool(clock);
        var source = new PendingShortCircuitInterceptor(sourceBacked: true);
        var first = pool.Rent(source.CreateInvocation(), RpcDeadline.Create(TimeSpan.FromSeconds(5), clock));
        var ready = first.WaitForReadyAsync();
        var oldTimer = clock.FirstTimer ?? throw new InvalidOperationException("expected armed timer");
        source.Publish(0, new InvalidOperationException(), default);
        await ready.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Ensure(first.TryClaim(out _), "source wins while the timer has an outstanding callback receipt");

        var release = LongRunningTestWorker.Run(first.Dispose);
        try
        {
            await release.WaitAsync(TimeSpan.FromSeconds(5));
            Ensure(oldTimer.AsyncDisposeCalls == 1 && !oldTimer.DisposalCompleted,
                "Dispose must not wait for an outstanding timer callback");

            var nextSource = new PendingShortCircuitInterceptor(sourceBacked: true);
            var next = pool.Rent(nextSource.CreateInvocation(), RpcDeadline.Create(TimeSpan.FromSeconds(10), clock));
            Ensure(!ReferenceEquals(first, next), "an incompletely disposed timer owner cannot be reused");
            var nextReady = next.WaitForReadyAsync();

            oldTimer.FireQueuedCallback();
            oldTimer.CompleteDisposal();
            Ensure(!nextReady.IsCompleted, "the queued old timer must not publish a new lease");
            nextSource.Publish(0, new InvalidOperationException(), default, value: 83);
            await nextReady.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Ensure(next.TryClaim(out var value) && value.GetValue<int>() == 83,
                "next lease receives its own result after delayed timer cleanup");
            next.Dispose();

            var following = pool.Rent(new ValueTask<SharpLinkClientInvocationResult>(
                new SharpLinkClientInvocationResult(89)), RpcDeadline.Create(TimeSpan.FromSeconds(5), clock));
            Ensure(ReferenceEquals(next, following),
                "only synchronously quiesced successful owners are retained");
            await following.WaitForReadyAsync();
            Ensure(following.TryClaim(out _), "retained owner can be used again");
            following.Dispose();
        }
        finally
        {
            oldTimer.CompleteDisposal();
            await LongRunningTestWorker.JoinAsync(release, TimeSpan.FromSeconds(5));
        }
        Ensure(clock.ActiveTimerCount == 0, "deferred and ordinary timers are both disposed");
    }

    private static void VerifyRacePoolCapacity()
    {
        var clock = new ManualTimeProvider();
        var pool = new UnaryInterceptorDeadlineRace.RetainedPool(clock);
        var count = UnaryInterceptorDeadlineRace.RetainedPool.Capacity + 1;
        var first = new UnaryInterceptorDeadlineRace[count];
        var second = new UnaryInterceptorDeadlineRace[count];
        for (var i = 0; i < count; i++)
            first[i] = RentCompleted();
        var initial = new HashSet<UnaryInterceptorDeadlineRace>(first);
        Ensure(initial.Count == count, "concurrent rentals must be distinct");
        foreach (var owner in first)
            owner.Dispose();

        var reused = 0;
        for (var i = 0; i < count; i++)
        {
            second[i] = RentCompleted();
            if (initial.Contains(second[i]))
                reused++;
        }
        Ensure(reused == UnaryInterceptorDeadlineRace.RetainedPool.Capacity &&
            new HashSet<UnaryInterceptorDeadlineRace>(second).Count == count,
            "retention is capped and overflow remains independently usable");
        foreach (var owner in second)
            owner.Dispose();

        UnaryInterceptorDeadlineRace RentCompleted()
        {
            var owner = pool.Rent(new ValueTask<SharpLinkClientInvocationResult>(
                new SharpLinkClientInvocationResult(97)), RpcDeadline.Create(TimeSpan.FromSeconds(5), clock));
            owner.WaitForReadyAsync().GetAwaiter().GetResult();
            Ensure(owner.TryClaim(out _), "completed source claim");
            return owner;
        }
    }

    private static async Task VerifySharedDeadlineSchedulerAsync()
    {
        var clock = new SchedulerTestProvider();
        using var scheduler = new UnaryInterceptorDeadlineScheduler(clock, shardCount: 1);
        var pool = new UnaryInterceptorDeadlineRace.RetainedPool(clock, scheduler);
        var ambient = new AsyncLocal<object?> { Value = new object() };
        var expectedAmbient = ambient.Value;

        var firstSource = new PendingShortCircuitInterceptor(sourceBacked: true);
        var secondSource = new PendingShortCircuitInterceptor(sourceBacked: true);
        var first = pool.Rent(firstSource.CreateInvocation(), RpcDeadline.Create(TimeSpan.FromSeconds(5), clock));
        var second = pool.Rent(secondSource.CreateInvocation(), RpcDeadline.Create(TimeSpan.FromSeconds(2), clock));
        var firstReady = first.WaitForReadyAsync().AsTask();
        var secondReady = second.WaitForReadyAsync().AsTask();
        Ensure(!firstReady.IsCompleted && !secondReady.IsCompleted && clock.CreatedTimerCount == 1,
            "two concurrent waits share one lazily created timer");
        Ensure(clock.TimerCreatedWithFlowSuppressed && !ExecutionContext.IsFlowSuppressed() &&
            ReferenceEquals(ambient.Value, expectedAmbient),
            "shared timer creation must not capture the first call's ambient context");

        clock.Advance(TimeSpan.FromSeconds(2));
        await secondReady.WaitAsync(TimeSpan.FromSeconds(5));
        Ensure(!second.TryClaim(out _) && !firstReady.IsCompleted,
            "an earlier inserted deadline must rearm the shared timer without expiring the later source");
        second.Dispose();
        Ensure(secondSource.Consumptions == 0,
            "a shared timer does not consume the abandoned physical source");
        secondSource.Publish(1, new InvalidOperationException("late shared deadline fault"), default);
        await secondSource.Consumed.WaitAsync(TimeSpan.FromSeconds(5));

        clock.Advance(TimeSpan.FromSeconds(3));
        await firstReady.WaitAsync(TimeSpan.FromSeconds(5));
        Ensure(!first.TryClaim(out _), "the later registered deadline is still delivered");
        first.Dispose();
        firstSource.Publish(0, new InvalidOperationException(), default);
        await firstSource.Consumed.WaitAsync(TimeSpan.FromSeconds(5));

        // No timer callback is run when the original source becomes terminal
        // exactly at its deadline. The logical claim still uses absolute time.
        var boundarySource = new PendingShortCircuitInterceptor(sourceBacked: true);
        var boundary = pool.Rent(boundarySource.CreateInvocation(), RpcDeadline.Create(TimeSpan.FromSeconds(2), clock));
        var boundaryReady = boundary.WaitForReadyAsync().AsTask();
        clock.AdvanceWithoutRunningTimers(TimeSpan.FromSeconds(2));
        boundarySource.Publish(1, new InvalidOperationException("boundary fault"), default);
        await boundaryReady.WaitAsync(TimeSpan.FromSeconds(5));
        Ensure(!boundary.TryClaim(out _), "source fault cannot replace an expired absolute deadline");
        boundary.Dispose();

        var followingSource = new PendingShortCircuitInterceptor(sourceBacked: true);
        var following = pool.Rent(followingSource.CreateInvocation(), RpcDeadline.Create(TimeSpan.FromSeconds(5), clock));
        var followingReady = following.WaitForReadyAsync().AsTask();
        followingSource.Publish(0, new InvalidOperationException(), default, value: 101);
        await followingReady.WaitAsync(TimeSpan.FromSeconds(5));
        Ensure(following.TryClaim(out var result) && result.GetValue<int>() == 101,
            "a source that succeeds before its deadline remains authoritative");
        following.Dispose();
        Ensure(firstSource.Consumptions == 1 && secondSource.Consumptions == 1 &&
            boundarySource.Consumptions == 1 && followingSource.Consumptions == 1,
            "each shared-scheduler source has exactly one physical consumer");
        Ensure(clock.CreatedTimerCount == 1 && clock.ActiveTimerCount == 1,
            "all drained waits retain just the single shard timer");
        scheduler.Dispose();
        Ensure(clock.ActiveTimerCount == 0, "a drained test scheduler releases its timer");
    }

    private static async Task VerifyStaleSharedDeadlineNotificationAsync()
    {
        var clock = new ManualTimeProvider();
        using var scheduler = new UnaryInterceptorDeadlineScheduler(clock, shardCount: 1);
        var pool = new UnaryInterceptorDeadlineRace.RetainedPool(clock, scheduler);
        var firstSource = new PendingShortCircuitInterceptor(sourceBacked: true);
        var first = pool.Rent(firstSource.CreateInvocation(), RpcDeadline.Create(TimeSpan.FromSeconds(5), clock));
        var firstReady = first.WaitForReadyAsync().AsTask();
        firstSource.Publish(0, new InvalidOperationException(), default, value: 103);
        await firstReady.WaitAsync(TimeSpan.FromSeconds(5));
        Ensure(first.TryClaim(out var firstResult) && firstResult.GetValue<int>() == 103,
            "claim the old lease successfully before its deadline");

        var popped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseNotification = new ManualResetEventSlim();
        scheduler.BeforeNotifyForTests = () =>
        {
            popped.TrySetResult();
            if (!releaseNotification.Wait(TimeSpan.FromSeconds(10)))
                throw new TimeoutException("shared deadline notification was not released");
        };
        var scan = LongRunningTestWorker.Run(() => clock.Advance(TimeSpan.FromSeconds(5)));
        try
        {
            await popped.Task.WaitAsync(TimeSpan.FromSeconds(5));
            first.Dispose();
            var nextSource = new PendingShortCircuitInterceptor(sourceBacked: true);
            var next = pool.Rent(nextSource.CreateInvocation(), RpcDeadline.Create(TimeSpan.FromSeconds(10), clock));
            Ensure(ReferenceEquals(first, next), "force the old owner to be rented before notification delivery");
            var nextReady = next.WaitForReadyAsync().AsTask();
            Ensure(!nextReady.IsCompleted, "the new lease must really be pending");

            releaseNotification.Set();
            await scan.WaitAsync(TimeSpan.FromSeconds(5));
            scheduler.BeforeNotifyForTests = null;
            Ensure(!nextReady.IsCompleted,
                "the popped old deadline notification must fail the new lease version check");
            clock.Advance(TimeSpan.FromSeconds(5));
            Ensure(!nextReady.IsCompleted, "the new absolute deadline is still in the future");
            nextSource.Publish(0, new InvalidOperationException(), default, value: 107);
            await nextReady.WaitAsync(TimeSpan.FromSeconds(5));
            Ensure(next.TryClaim(out var result) && result.GetValue<int>() == 107 &&
                nextSource.Consumptions == 1 && firstSource.Consumptions == 1,
                "the reused owner accepts only its new physical result");
            next.Dispose();
        }
        finally
        {
            releaseNotification.Set();
            await LongRunningTestWorker.JoinAsync(scan, TimeSpan.FromSeconds(5));
            scheduler.BeforeNotifyForTests = null;
        }
    }

    private static async Task VerifySharedSchedulerOverflowAsync()
    {
        var clock = new ManualTimeProvider();
        using var scheduler = new UnaryInterceptorDeadlineScheduler(clock, shardCount: 1);
        var pool = new UnaryInterceptorDeadlineRace.RetainedPool(clock, scheduler);
        var count = UnaryInterceptorDeadlineScheduler.ShardCapacity + 1;
        var owners = new UnaryInterceptorDeadlineRace[count];
        var sources = new PendingShortCircuitInterceptor[count];
        var ready = new Task[count];
        for (var i = 0; i < count; i++)
        {
            var source = sources[i] = new PendingShortCircuitInterceptor(sourceBacked: true);
            owners[i] = pool.Rent(source.CreateInvocation(),
                RpcDeadline.Create(TimeSpan.FromSeconds(i == count - 1 ? 1 : 10), clock));
            ready[i] = owners[i].WaitForReadyAsync().AsTask();
            Ensure(!ready[i].IsCompleted, "every overflow fixture source must initially be pending");
        }

        Ensure(clock.CreatedTimerCount == 2,
            "a full shard uses one additional independent R3 timer, not an unbounded shared table");
        clock.Advance(TimeSpan.FromSeconds(1));
        await ready[^1].WaitAsync(TimeSpan.FromSeconds(5));
        Ensure(!owners[^1].TryClaim(out _) && sources[^1].Consumptions == 0,
            "overflow keeps independent exact deadline and physical consumption semantics");
        owners[^1].Dispose();
        sources[^1].Publish(1, new InvalidOperationException("overflow late fault"), default);
        await sources[^1].Consumed.WaitAsync(TimeSpan.FromSeconds(5));

        for (var i = 0; i < count - 1; i++)
        {
            Ensure(!ready[i].IsCompleted, "overflow expiry must not complete shared registrations");
            sources[i].Publish(0, new InvalidOperationException(), default, value: i);
            await ready[i].WaitAsync(TimeSpan.FromSeconds(5));
            Ensure(owners[i].TryClaim(out var value) && value.GetValue<int>() == i &&
                sources[i].Consumptions == 1, "shared slot preserves the individual source result");
            owners[i].Dispose();
        }
        Ensure(clock.ActiveTimerCount == 1, "the overflow timer is disposed and the shared timer remains");
        scheduler.Dispose();
        Ensure(clock.ActiveTimerCount == 0, "the drained shared timer is released");
    }

    private sealed class SchedulerTestProvider : TimeProvider
    {
        private readonly ManualTimeProvider _clock = new();

        internal bool TimerCreatedWithFlowSuppressed { get; private set; }
        internal int CreatedTimerCount => _clock.CreatedTimerCount;
        internal int ActiveTimerCount => _clock.ActiveTimerCount;
        internal void Advance(TimeSpan elapsed) => _clock.Advance(elapsed);
        internal void AdvanceWithoutRunningTimers(TimeSpan elapsed) => _clock.AdvanceWithoutRunningTimers(elapsed);
        public override long TimestampFrequency => _clock.TimestampFrequency;
        public override long GetTimestamp() => _clock.GetTimestamp();
        public override DateTimeOffset GetUtcNow() => _clock.GetUtcNow();
        public override TimeZoneInfo LocalTimeZone => _clock.LocalTimeZone;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            TimerCreatedWithFlowSuppressed = ExecutionContext.IsFlowSuppressed();
            return _clock.CreateTimer(callback, state, dueTime, period);
        }
    }

    private sealed class DeferredDisposalProvider : TimeProvider
    {
        private readonly ManualTimeProvider _clock = new();

        internal DeferredTimer? FirstTimer { get; private set; }
        internal int ActiveTimerCount => _clock.ActiveTimerCount;
        public override long TimestampFrequency => _clock.TimestampFrequency;
        public override long GetTimestamp() => _clock.GetTimestamp();
        public override DateTimeOffset GetUtcNow() => _clock.GetUtcNow();
        public override TimeZoneInfo LocalTimeZone => _clock.LocalTimeZone;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new DeferredTimer(_clock.CreateTimer(callback, state, dueTime, period),
                callback, state, FirstTimer is null);
            FirstTimer ??= timer;
            return timer;
        }

        internal sealed class DeferredTimer(ITimer inner, TimerCallback callback, object? state, bool defer) : ITimer
        {
            private readonly TaskCompletionSource _disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private int _asyncDisposeCalls;

            internal int AsyncDisposeCalls => Volatile.Read(ref _asyncDisposeCalls);
            internal bool DisposalCompleted => _disposed.Task.IsCompleted;
            internal void FireQueuedCallback() => callback(state);
            internal void CompleteDisposal() => _disposed.TrySetResult();

            public bool Change(TimeSpan dueTime, TimeSpan period) => inner.Change(dueTime, period);
            public void Dispose() => inner.Dispose();

            public ValueTask DisposeAsync()
            {
                Interlocked.Increment(ref _asyncDisposeCalls);
                inner.Dispose();
                if (defer)
                    return new ValueTask(_disposed.Task);
                CompleteDisposal();
                return ValueTask.CompletedTask;
            }
        }
    }

    private static async Task VerifyPooledDeadlineObserverAsync()
    {
        var ambient = new AsyncLocal<string?> { Value = "caller" };
        var interceptor = new ObserverSequenceInterceptor(ambient);
        var transport = new TestClientTransportFactory();
        await using var client = ClientBuilderTestHelper.Build(transport, builder =>
        {
            builder.UseTimeProvider(TimeProvider.System);
            builder.UseRequestTimeout(TimeSpan.FromSeconds(30));
            builder.AddInterceptor(interceptor);
        });
        var inspector = (ISharpLinkClientDrainInspector)client;
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var fault = new InvalidOperationException("pooled observer failure");
        var invocations = new ValueTask<int>[4];

        // Complete multiple logical operations without consuming their public
        // results. The private deadline observer must still be consumed by
        // the chain exactly once; a later call cannot overwrite an old result.
        for (var i = 0; i < invocations.Length; i++)
        {
            var source = new PendingShortCircuitInterceptor(sourceBacked: true);
            interceptor.NextSource = source;
            ambient.Value = "caller-" + i;
            var expectedAmbient = ambient.Value;
            var invocation = invocations[i] = InvokeUnary(client, SharpLinkClient.NStudyPreparedSite.Unprepared);
            Ensure(!invocation.IsCompleted && source.Calls == 1 &&
                ReferenceEquals(interceptor.ObservedAmbient, expectedAmbient) && ambient.Value == expectedAmbient,
                "async launch must restore caller context and suspend on the real interceptor source");

            var outcome = i == 1 ? 1 : i == 2 ? 2 : 0;
            source.Publish(outcome, fault, cancellation.Token, value: 101 + i);
            var started = Stopwatch.GetTimestamp();
            while (!invocation.IsCompleted || inspector.ActiveCallCount != 0)
            {
                if (Stopwatch.GetElapsedTime(started) >= TimeSpan.FromSeconds(5))
                    throw new TimeoutException("private observer did not complete before public consumption");
                await Task.Delay(1);
            }

            Ensure(source.Consumptions == 1 && ambient.Value == expectedAmbient,
                "logical completion consumes the physical source once without changing caller context");
            var context = interceptor.LastContext ?? throw new InvalidOperationException("missing context");
            Ensure(context.Status == (outcome == 0 ? SharpLinkInvocationStatus.Succeeded :
                outcome == 1 ? SharpLinkInvocationStatus.Failed : SharpLinkInvocationStatus.Cancelled),
                "the outer chain records the original terminal status before public consumption");
        }

        // Consume in reverse order, after the private observer has been able
        // to reuse its state on intervening calls.
        for (var i = invocations.Length - 1; i >= 0; i--)
        {
            int? result = null;
            Exception? error = null;
            try { result = await invocations[i].ConfigureAwait(false); }
            catch (Exception exception) { error = exception; }

            Ensure(i switch
            {
                1 => ReferenceEquals(error, fault),
                2 => error is OperationCanceledException canceled &&
                    canceled.CancellationToken == cancellation.Token,
                _ => error is null && result == 101 + i,
            }, "delayed public consumption preserves each original outcome");
        }
        Ensure(inspector.ActiveCallCount == 0 && client.State == SharpLinkConnectionState.Created,
            "all logical calls drain without a physical connection");
    }

    private static async Task VerifyTypedChainPoolingBoundariesAsync()
    {
        var clock = TimeProvider.System;
        var deadline = RpcDeadline.Create(TimeSpan.FromSeconds(30), clock);
        Ensure(SharpLinkClient.CanPoolUnaryInterceptorChain<RpcEmptyRequest, int>(deadline, clock),
            "noncollectible timed System Unary is eligible for the pooled typed chain");
        var customClock = new ManualTimeProvider();
        Ensure(!SharpLinkClient.CanPoolUnaryInterceptorChain<RpcEmptyRequest, int>(default, clock) &&
            !SharpLinkClient.CanPoolUnaryInterceptorChain<RpcEmptyRequest, int>(
                RpcDeadline.Create(TimeSpan.FromSeconds(30), customClock), customClock),
            "untimed and custom-clock paths stay on the ordinary builder");

        // An actual collectible response and request type must select the
        // fallback; a suspended local RPC verifies the response path without
        // creating a transport or registering a codec in a global cache.
        var assembly = AssemblyBuilder.DefineDynamicAssembly(
            new AssemblyName("SharpLink.TypedChain.CollectibleProbe"), AssemblyBuilderAccess.RunAndCollect);
        var type = assembly.DefineDynamicModule("Probe")
            .DefineType("CollectibleResponse", TypeAttributes.Public | TypeAttributes.Class)
            .CreateType()!;
        Ensure(type.IsCollectible, "the probe must use an actual collectible type");
        var probe = typeof(SharpLinkClientInterceptorDeadlineTests).GetMethod(
            nameof(VerifyCollectibleTypedChainAsync), BindingFlags.NonPublic | BindingFlags.Static)!;
        await (Task)probe.MakeGenericMethod(type).Invoke(null, null)!;

        var interceptor = new CompletedTypedChainInterceptor();
        var transport = new TestClientTransportFactory();
        await using var client = ClientBuilderTestHelper.Build(transport, builder =>
        {
            builder.UseTimeProvider(TimeProvider.System);
            builder.UseRequestTimeout(TimeSpan.FromSeconds(30));
            builder.AddInterceptor(interceptor);
        });
        var inspector = (ISharpLinkClientDrainInspector)client;
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var fault = new InvalidOperationException("completed typed chain fault");
        // Exercise success, completed failure and completed cancellation before
        // the internal consumer is selected. Every logical count must drain
        // even while the public ValueTask is deliberately left unconsumed.
        var results = new ValueTask<int>[6];
        for (var i = 0; i < results.Length; i++)
        {
            interceptor.Outcome = i % 3 == 0
                ? ValueTask.FromResult(new SharpLinkClientInvocationResult(201 + i))
                : i % 3 == 1
                    ? ValueTask.FromException<SharpLinkClientInvocationResult>(fault)
                    : ValueTask.FromCanceled<SharpLinkClientInvocationResult>(cancellation.Token);
            results[i] = InvokeUnary(client, SharpLinkClient.NStudyPreparedSite.Unprepared);
            Ensure(results[i].IsCompleted && inspector.ActiveCallCount == 0,
                "an already terminal chain must complete logical ownership before public consumption");
        }

        for (var i = results.Length - 1; i >= 0; i--)
        {
            Exception? error = null;
            int? value = null;
            try { value = await results[i].ConfigureAwait(false); }
            catch (Exception exception) { error = exception; }
            Ensure((i % 3) switch
            {
                0 => error is null && value == 201 + i,
                1 => ReferenceEquals(error, fault),
                _ => error is OperationCanceledException canceled &&
                    canceled.CancellationToken == cancellation.Token,
            }, "the completed chain preserves its exact outcome after other calls");
        }
        Ensure(interceptor.Calls == results.Length && inspector.ActiveCallCount == 0 &&
            client.State == SharpLinkConnectionState.Created, "completed short circuits drain once");
    }

    private static async Task VerifyCollectibleTypedChainAsync<T>()
    {
        var clock = TimeProvider.System;
        var deadline = RpcDeadline.Create(TimeSpan.FromSeconds(30), clock);
        Ensure(typeof(T).IsCollectible &&
            !SharpLinkClient.CanPoolUnaryInterceptorChain<RpcEmptyRequest, T>(deadline, clock) &&
            !SharpLinkClient.CanPoolUnaryInterceptorChain<T, int>(deadline, clock),
            "collectible request and response types must both select the ordinary builder");
        var source = new TaskCompletionSource<SharpLinkClientInvocationResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var interceptor = new CompletedTypedChainInterceptor
        {
            Outcome = new ValueTask<SharpLinkClientInvocationResult>(source.Task),
        };
        var transport = new TestClientTransportFactory();
        await using var client = ClientBuilderTestHelper.Build(transport, builder =>
        {
            builder.UseTimeProvider(clock);
            builder.UseRequestTimeout(TimeSpan.FromSeconds(30));
            builder.AddInterceptor(interceptor);
        });
        var request = default(RpcEmptyRequest);
        var expected = Activator.CreateInstance<T>();
        var invocation = client.InvokeUnary(SMethod, in request, RpcEmptyRequestCodec.Instance,
            new ShortCircuitCodec<T>(), metadata: null, cancellationToken: default,
            SharpLinkClient.NStudyPreparedSite.Unprepared);
        try
        {
            Ensure(!invocation.IsCompleted && interceptor.Calls == 1,
                "the collectible typed chain must actually suspend");
        }
        finally
        {
            source.TrySetResult(new SharpLinkClientInvocationResult(expected));
        }
        var value = await invocation.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Ensure(ReferenceEquals(value, expected) && ((ISharpLinkClientDrainInspector)client).ActiveCallCount == 0 &&
            client.State == SharpLinkConnectionState.Created,
            "the collectible fallback returns its original response and drains without transport");
    }

    private sealed class ShortCircuitCodec<T> : IRpcCodec<T>
    {
        public void Serialize(in T value, IBufferWriter<byte> buffer)
            => throw new InvalidOperationException("short circuit must not serialize");

        public T? Deserialize(in ReadOnlySequence<byte> buffer)
            => throw new InvalidOperationException("short circuit must not deserialize");
    }

    private sealed class CompletedTypedChainInterceptor : ISharpLinkClientInterceptor
    {
        internal ValueTask<SharpLinkClientInvocationResult> Outcome;
        internal int Calls;

        public ValueTask<SharpLinkClientInvocationResult> InvokeAsync(
            SharpLinkClientInvocationContext context, SharpLinkClientInvocationDelegate next)
        {
            Calls++;
            return Outcome;
        }
    }

    private sealed class ObserverSequenceInterceptor(AsyncLocal<string?> ambient) : ISharpLinkClientInterceptor
    {
        internal PendingShortCircuitInterceptor? NextSource;
        internal SharpLinkClientInvocationContext? LastContext;
        internal string? ObservedAmbient;

        public ValueTask<SharpLinkClientInvocationResult> InvokeAsync(
            SharpLinkClientInvocationContext context, SharpLinkClientInvocationDelegate next)
        {
            ObservedAmbient = ambient.Value;
            ambient.Value = "interceptor";
            LastContext = context;
            var source = NextSource ?? throw new InvalidOperationException("missing source");
            NextSource = null;
            return source.InvokeAsync(context, next);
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
            return CreateInvocation();
        }

        internal ValueTask<SharpLinkClientInvocationResult> CreateInvocation()
            => sourceBacked ? new(this, _source.Version) : new(_task.Task);

        internal void Publish(int outcome, Exception fault, CancellationToken token, int value = 73)
        {
            if (Interlocked.Exchange(ref _published, 1) != 0)
                throw new InvalidOperationException("source already published");
            var result = new SharpLinkClientInvocationResult(value);
            if (sourceBacked)
            {
                if (outcome == 0) _source.SetResult(result);
                else _source.SetException(outcome == 1 ? fault : new OperationCanceledException(token));
            }
            else if (outcome == 0) _task.SetResult(result);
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
