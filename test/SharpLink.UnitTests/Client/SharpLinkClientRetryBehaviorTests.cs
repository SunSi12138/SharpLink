using System.Buffers.Binary;
using System.Collections.Generic;
using System.Threading;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using SharpLink.Abstractions;
using SharpLink.Client;
using SharpLink.Sdk;
using SharpLink.UnitTests.Runtime;
using static SharpLink.UnitTests.Client.SharpLinkClientRetryBehaviorSupport;
using static SharpLink.UnitTests.Client.SharpLinkClientRetrySharedSupport;

namespace SharpLink.UnitTests.Client;

public sealed class SharpLinkClientRetryBehaviorTests
{
    [Test]
    public async Task IdempotentUnaryShouldRetryRemoteUnavailableAndExposeResponseObservation()
    {
        var transport = new TestClientTransportFactory();
        var policy = new RecordingRetryPolicy();
        await using var client = ClientBuilderTestHelper.Build(transport, builder =>
        {
            ConfigureRetry(builder, RetryOptions(2, TimeSpan.Zero));
            builder.UseRetryPolicy(policy);
            builder.DisableRequestTimeout();
        });
        await client.ConnectAsync();
        var prepared = await ClientInvokerTestHelper.PrepareAsync(client, transport);

        var invocation = ClientInvokerTestHelper.InvokeIdempotentUnaryAsync(client, prepared: prepared).AsTask();
        var firstRequest = WaitForBoundRequestAsync(transport, slot: 0);
        if (ReferenceEquals(await Task.WhenAny(firstRequest, invocation), invocation))
        {
            var result = await invocation;
            throw new InvalidOperationException(
                $"invocation completed with result {result} before first request emission");
        }
        var first = await firstRequest;
        await InjectErrorAsync(transport, first, SharpLinkErrorCode.Unavailable);
        var secondRequest = WaitForBoundRequestAsync(transport, slot: 0);
        if (ReferenceEquals(await Task.WhenAny(secondRequest, invocation), invocation))
        {
            var result = await invocation;
            throw new InvalidOperationException(
                $"invocation completed with result {result} before retry request emission");
        }
        var second = await secondRequest;
        await transport.Connection.InjectInt32ResponseAsync(unchecked((long)second.RequestId));

        Ensure(await invocation == 0, "second attempt result");
        Ensure(policy.Count == 1, "policy invocation count");
        Ensure(policy.LastContext.Attempt == 1, "first completed attempt");
        Ensure(policy.LastContext.ErrorCode == SharpLinkErrorCode.Unavailable, "remote unavailable code");
        Ensure(policy.LastContext.ResponseObserved, "remote error is an observed response");
    }

    [Test]
    public async Task NonIdempotentUnaryAndResourceExhaustedShouldNotRetry()
    {
        var transport = new TestClientTransportFactory();
        await using var client = CreateRetryClient(transport, policy: null, maxAttempts: 3);
        await client.ConnectAsync();
        var prepared = await ClientInvokerTestHelper.PrepareAsync(client, transport);

        var nonIdempotent = ClientInvokerTestHelper.InvokeUnaryAsync(client, prepared: prepared).AsTask();
        var first = await WaitForBoundRequestAsync(transport, slot: 0, methodId: 2);
        await InjectErrorAsync(transport, first, SharpLinkErrorCode.Unavailable);
        var nonIdempotentError = await EnsureThrows<SharpLinkException>(nonIdempotent);
        Ensure(nonIdempotentError.Code == SharpLinkErrorCode.Unavailable, "non-idempotent result");
        Ensure(!await transport.Connection.TryWaitForSentPacket(
            ProtocolV2FrameType.Request, TimeSpan.FromMilliseconds(100)), "non-idempotent no second request");

        var idempotent = ClientInvokerTestHelper.InvokeIdempotentUnaryAsync(client, prepared: prepared).AsTask();
        var resourceExhausted = await WaitForBoundRequestAsync(transport, slot: 0);
        await InjectErrorAsync(transport, resourceExhausted, SharpLinkErrorCode.ResourceExhausted);
        var resourceError = await EnsureThrows<SharpLinkException>(idempotent);
        Ensure(resourceError.Code == SharpLinkErrorCode.ResourceExhausted, "resource exhausted result");
        Ensure(!await transport.Connection.TryWaitForSentPacket(
            ProtocolV2FrameType.Request, TimeSpan.FromMilliseconds(100)), "resource exhausted no second request");

        // The caller can defer consuming the public result without retaining the
        // retry loop's logical call or blocking subsequent successful attempts.
        var late = ClientInvokerTestHelper.InvokeIdempotentUnaryAsync(client, prepared: prepared);
        var third = await WaitForBoundRequestAsync(transport, slot: 0);
        Ensure(!late.IsCompleted, "first successful attempt genuinely pending");
        await transport.Connection.InjectInt32ResponseAsync(unchecked((long)third.RequestId));
        Ensure(SpinWait.SpinUntil(() => late.IsCompleted && client.ActiveClientCallCount == 0 &&
            ((ISharpLinkClientDrainInspector)client).ActiveCallCount == 0, TimeSpan.FromSeconds(5)),
            "retry result must release its logical and attempt counts before caller consumption");

        var following = ClientInvokerTestHelper.InvokeIdempotentUnaryAsync(client, prepared: prepared).AsTask();
        var fourth = await WaitForBoundRequestAsync(transport, slot: 0);
        await transport.Connection.InjectInt32ResponseAsync(unchecked((long)fourth.RequestId));
        Ensure(await following == 0, "subsequent first attempt succeeds");
        Ensure(await late == 0, "deferred public result remains valid");
        await VerifyRetryBuilderModesAsync();
    }

    private static async Task VerifyRetryBuilderModesAsync()
    {
        var pending = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pooled = ProbeRetryBuilderAsync(0, pending.Task);
        Ensure(!pooled.IsCompleted, "non-collectible builder must suspend");
        var bridge = pooled.AsTask();
        Ensure(!pooled.Equals(new ValueTask<int>(bridge)), "non-collectible closure uses source-backed pooling");
        pending.SetResult(17);
        Ensure(await bridge == 17, "pooled builder forwards result");

        var assembly = AssemblyBuilder.DefineDynamicAssembly(
            new AssemblyName("RetryBuilderCollectibleRequest"), AssemblyBuilderAccess.RunAndCollect);
        var requestType = assembly.DefineDynamicModule("Main")
            .DefineType("RetryRequest", TypeAttributes.Public).CreateType()!;
        Ensure(requestType.IsCollectible, "collectible request type");
        var method = typeof(SharpLinkClientRetryBehaviorTests)
            .GetMethod(nameof(ProbeRetryBuilderAsync), BindingFlags.Static | BindingFlags.NonPublic)!
            .MakeGenericMethod(requestType);
        var fallbackPending = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fallback = (ValueTask<int>)method.Invoke(null, [Activator.CreateInstance(requestType), fallbackPending.Task])!;
        Ensure(!fallback.IsCompleted, "collectible builder must suspend");
        var fallbackTask = fallback.AsTask();
        Ensure(fallback.Equals(new ValueTask<int>(fallbackTask)), "collectible request closure uses ordinary Task backing");
        fallbackPending.SetResult(23);
        Ensure(await fallbackTask == 23, "ordinary builder forwards result");
    }

    [AsyncMethodBuilder(typeof(CollectibleAwarePoolingAsyncValueTaskMethodBuilder<>))]
    private static async ValueTask<int> ProbeRetryBuilderAsync<TRequest>(TRequest request, Task<int> pending)
    {
        var result = await pending.ConfigureAwait(false);
        GC.KeepAlive(request);
        return result;
    }

    [Test]
    public async Task RetryShouldHonorDeadlineAndCancellationDuringDelay()
    {
        var deadlineProvider = new ManualTimeProvider();
        var deadlineTransport = new TestClientTransportFactory();
        var deadlinePolicy = new DelayingRetryPolicy(TimeSpan.FromSeconds(5));
        await using var deadlineClient = ClientBuilderTestHelper.Build(deadlineTransport, builder =>
        {
            builder.UseTimeProvider(deadlineProvider);
            ConfigureRetry(builder, RetryOptions(2, TimeSpan.Zero));
            builder.UseRetryPolicy(deadlinePolicy);
            builder.UseRequestTimeout(TimeSpan.FromSeconds(5));
        });
        await deadlineClient.ConnectAsync();
        var deadlineSite = await ClientInvokerTestHelper.PrepareAsync(deadlineClient, deadlineTransport);

        var deadlineInvocation = ClientInvokerTestHelper.InvokeIdempotentUnaryAsync(deadlineClient, prepared: deadlineSite).AsTask();
        var deadlineRequest = await WaitForBoundRequestAsync(deadlineTransport, slot: 0);
        await InjectErrorAsync(deadlineTransport, deadlineRequest, SharpLinkErrorCode.Unavailable);
        await deadlinePolicy.EvaluationStarted.WaitAsync(TimeSpan.FromSeconds(2));
        Ensure(!deadlineInvocation.IsCompleted,
            "the retry delay must remain pending before the fake deadline advances");
        deadlineProvider.Advance(TimeSpan.FromSeconds(5));
        var deadlineError = await EnsureThrows<SharpLinkException>(deadlineInvocation);
        Ensure(deadlineError.Code == SharpLinkErrorCode.DeadlineExceeded, "retry delay deadline result");
        Ensure(!await deadlineTransport.Connection.TryWaitForSentPacket(
            ProtocolV2FrameType.Request, TimeSpan.FromMilliseconds(100)), "deadline no second request");

        var cancellationProvider = new ManualTimeProvider();
        var cancellationTransport = new TestClientTransportFactory();
        await using var cancellationClient = ClientBuilderTestHelper.Build(cancellationTransport, builder =>
        {
            builder.UseTimeProvider(cancellationProvider);
            builder.DisableRequestTimeout();
            ConfigureRetry(builder, RetryOptions(2, TimeSpan.FromSeconds(1)));
        });
        await cancellationClient.ConnectAsync();
        var cancellationSite = await ClientInvokerTestHelper.PrepareAsync(cancellationClient, cancellationTransport);
        using var cancellation = new CancellationTokenSource();
        var cancellationInvocation = ClientInvokerTestHelper.InvokeIdempotentUnaryAsync(
            cancellationClient, cancellationToken: cancellation.Token, prepared: cancellationSite).AsTask();
        var cancellationRequest = await WaitForBoundRequestAsync(cancellationTransport, slot: 0);
        await InjectErrorAsync(cancellationTransport, cancellationRequest, SharpLinkErrorCode.Unavailable);
        Ensure(SpinWait.SpinUntil(() => cancellationProvider.EarliestTimerTimestamp == TimeSpan.TicksPerSecond,
            TimeSpan.FromSeconds(2)) && !cancellationInvocation.IsCompleted,
            "untimed single-slice retry must have an armed delay before cancellation");
        cancellation.Cancel();
        await EnsureThrows<OperationCanceledException>(cancellationInvocation);
        Ensure(SpinWait.SpinUntil(() => cancellationProvider.EarliestTimerTimestamp > TimeSpan.TicksPerSecond,
            TimeSpan.FromSeconds(2)), "cancellation must retire the original delay timer");
        Ensure(!await cancellationTransport.Connection.TryWaitForSentPacket(
            ProtocolV2FrameType.Request, TimeSpan.FromMilliseconds(100)), "cancel no second request");

        await VerifyTimedRetryCallerCancellationAsync();
        await VerifyRepeatedBackoffTerminalAsync(RepeatedBackoffTerminal.Caller);
        await VerifyRepeatedBackoffTerminalAsync(RepeatedBackoffTerminal.Deadline);
    }

    [Test]
    public async Task ClientStopShouldCancelCustomRetryBackoffPromptly()
    {
        foreach (var delay in new[] { TimeSpan.FromSeconds(1), TimeSpan.MaxValue })
        {
            var clock = new ManualTimeProvider();
            var transport = new TestClientTransportFactory();
            var policy = new DelayingRetryPolicy(delay);
            await using var client = ClientBuilderTestHelper.Build(transport, builder =>
            {
                builder.UseTimeProvider(clock);
                builder.DisableRequestTimeout();
                ConfigureRetry(builder, RetryOptions(2, TimeSpan.Zero));
                builder.UseRetryPolicy(policy);
            });
            await client.ConnectAsync();
            var prepared = await ClientInvokerTestHelper.PrepareAsync(client, transport);

            var expectedTimerTimestamp = delay == TimeSpan.MaxValue
                ? SharpLinkTimer.MaximumDelay.Ticks
                : delay.Ticks;
            var invocation = ClientInvokerTestHelper.InvokeIdempotentUnaryAsync(client, prepared: prepared).AsTask();
            var request = await WaitForBoundRequestAsync(transport, slot: 0);
            // Negative control: existing connection heartbeat timer must not satisfy the retry backoff predicate.
            Ensure(!clock.HasActiveTimerAt(expectedTimerTimestamp),
                "connection heartbeat timer must not satisfy the retry backoff due-time predicate");
            await InjectErrorAsync(transport, request, SharpLinkErrorCode.Unavailable);
            await policy.EvaluationStarted.WaitAsync(TimeSpan.FromSeconds(2));
            Ensure(SpinWait.SpinUntil(() => clock.HasActiveTimerAt(expectedTimerTimestamp),
                TimeSpan.FromSeconds(2)) && !invocation.IsCompleted,
                "exact retry backoff delay slice timer must be armed before stop");

            var stoppedAt = Stopwatch.GetTimestamp();
            var stop = client.StopAsync().AsTask();
            var exception = await EnsureThrows<SharpLinkException>(
                invocation.WaitAsync(TimeSpan.FromSeconds(5)));
            await stop.WaitAsync(TimeSpan.FromSeconds(5));

            Ensure(exception.Code == SharpLinkErrorCode.ConnectionClosed, "stopped retry backoff error code");
            Ensure(clock.GetTimestamp() == 0,
                "manual retry backoff clock must not advance for client stop cancellation");
            Ensure(Stopwatch.GetElapsedTime(stoppedAt) < TimeSpan.FromSeconds(5),
                "client stop must cancel the custom retry backoff promptly");
            await clock.WaitForTimersDrainedAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Ensure(!await transport.Connection.TryWaitForSentPacket(
                ProtocolV2FrameType.Request, TimeSpan.FromMilliseconds(100)), "stopping must not emit a retry");
        }

        await VerifyTimedRetryShutdownAndDeadlineAsync();
        await VerifyRepeatedBackoffTerminalAsync(RepeatedBackoffTerminal.Shutdown);
    }

    [Test]
    public async Task TimedRetryShouldKeepAdmissionReportAndFinalZeroDelaySeparate()
    {
        var transport = new TestClientTransportFactory();
        var admission = new RejectOnceWithRetryAfterPolicy(TimeSpan.FromMilliseconds(5));
        await using var client = ClientBuilderTestHelper.BuildEndpoint(Endpoint("retry", 5001), transport, builder =>
        {
            ConfigureRetry(builder, RetryOptions(3, TimeSpan.Zero));
            builder.UseRequestTimeout(TimeSpan.FromSeconds(5));
            builder.UseEndpointAdmission(admission);
        });
        await client.ConnectAsync();
        var prepared = await ClientInvokerTestHelper.PrepareAsync(client, transport);
        using var caller = new CancellationTokenSource();
        var invocation = ClientInvokerTestHelper.InvokeIdempotentUnaryAsync(
            client, cancellationToken: caller.Token, prepared: prepared).AsTask();

        // Attempt 1 was denied before transport and owned no lease. Attempt 2 goes over
        // the wire after a real positive wait; its Unavailable makes the final delay zero.
        var second = await WaitForBoundRequestAsync(transport, slot: 0);
        await InjectErrorAsync(transport, second, SharpLinkErrorCode.Unavailable);
        var third = await WaitForBoundRequestAsync(transport, slot: 0);
        await transport.Connection.InjectInt32ResponseAsync(unchecked((long)third.RequestId));
        Ensure(await invocation.WaitAsync(TimeSpan.FromSeconds(5)) == 0, "the final admitted attempt succeeds");
        Ensure(admission.AcquireCount == 3 && admission.ReportCount == 2,
            $"expected 3 acquisitions and 2 physical reports; got {admission.AcquireCount}/{admission.ReportCount}");
    }

    private enum RepeatedBackoffTerminal
    {
        Caller,
        Deadline,
        Shutdown
    }

    private static async Task VerifyRepeatedBackoffTerminalAsync(RepeatedBackoffTerminal terminal)
    {
        var clock = new ManualTimeProvider();
        var transport = new TestClientTransportFactory();
        var delay = TimeSpan.FromMilliseconds(10);
        await using var client = ClientBuilderTestHelper.Build(transport, builder =>
        {
            builder.UseTimeProvider(clock);
            ConfigureRetry(builder, RetryOptions(3, delay));
            builder.UseRequestTimeout(terminal == RepeatedBackoffTerminal.Deadline
                ? delay + delay
                : TimeSpan.FromSeconds(5));
        });
        await client.ConnectAsync();
        var prepared = await ClientInvokerTestHelper.PrepareAsync(client, transport);
        using var caller = new CancellationTokenSource();
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var invocation = ClientInvokerTestHelper.InvokeIdempotentUnaryAsync(
            client, cancellationToken: caller.Token, prepared: prepared).AsTask();
        await FailAttemptAndWaitForTimerAsync(0);
        clock.Advance(delay);
        await FailAttemptAndWaitForTimerAsync(delay.Ticks);
        Ensure(!invocation.IsCompleted, "the second backoff is pending before the chosen terminal wins");

        switch (terminal)
        {
            case RepeatedBackoffTerminal.Caller:
                caller.Cancel();
                var canceled = await EnsureThrows<OperationCanceledException>(invocation.WaitAsync(budget.Token));
                Ensure(canceled.CancellationToken.IsCancellationRequested, "second backoff observes cancellation");
                break;
            case RepeatedBackoffTerminal.Deadline:
                clock.Advance(delay);
                var deadline = await EnsureThrows<SharpLinkException>(invocation.WaitAsync(budget.Token));
                Ensure(deadline.Code == SharpLinkErrorCode.DeadlineExceeded,
                    "the original deadline wins the exact second-backoff boundary");
                break;
            default:
                var stop = client.StopAsync().AsTask();
                var stopped = await EnsureThrows<SharpLinkException>(invocation.WaitAsync(budget.Token));
                Ensure(stopped.Code == SharpLinkErrorCode.ConnectionClosed, "second backoff observes client stop");
                await stop.WaitAsync(budget.Token);
                break;
        }

        Ensure(clock.EarliestTimerTimestamp != 2 * delay.Ticks,
            "the chosen terminal retires the already armed second-backoff timer");
        if (terminal != RepeatedBackoffTerminal.Shutdown)
            Ensure(!await transport.Connection.TryWaitForSentPacket(
                ProtocolV2FrameType.Request, TimeSpan.FromMilliseconds(100)), "terminal must prevent the third request");

        async Task FailAttemptAndWaitForTimerAsync(long now)
        {
            var frame = await WaitForBoundRequestAsync(transport, slot: 0);
            int pastTimers = clock.CreatedTimerCount;
            await InjectErrorAsync(transport, frame, SharpLinkErrorCode.Unavailable);
            while (clock.CreatedTimerCount <= pastTimers || clock.EarliestTimerTimestamp != now + delay.Ticks)
                await Task.Delay(1, budget.Token);
        }
    }

    private static async Task VerifyTimedRetryShutdownAndDeadlineAsync()
    {
        var clock = TimeProvider.System;
        await using var client = ClientBuilderTestHelper.Build(new TestClientTransportFactory(),
            builder => builder.UseTimeProvider(clock));
        var delay = TimeSpan.FromSeconds(30);
        var expiresFirst = RpcDeadline.Create(TimeSpan.FromMilliseconds(50), clock);
        Ensure(!await WaitForTimedRetryAsync(client, delay, expiresFirst, CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(5)),
            "the original absolute deadline must win over a longer Retry delay");

        var longDeadline = RpcDeadline.Create(TimeSpan.FromMinutes(1), clock);
        var waits = new Task<bool>[24];
        for (var i = 0; i < waits.Length; i++)
        {
            waits[i] = WaitForTimedRetryAsync(client, delay, longDeadline, CancellationToken.None);
            Ensure(!waits[i].IsCompleted, "each timed Retry must be pending before shutdown");
        }

        var stopping = client.StopAsync().AsTask();
        foreach (var wait in waits)
        {
            var error = await EnsureThrows<SharpLinkException>(wait.WaitAsync(TimeSpan.FromSeconds(5)));
            Ensure(error.Code == SharpLinkErrorCode.ConnectionClosed,
                "shutdown must remain ConnectionClosed for every pending Retry delay");
        }
        await stopping.WaitAsync(TimeSpan.FromSeconds(5));

        var stopped = await EnsureThrows<SharpLinkException>(
            WaitForTimedRetryAsync(client, delay, expiresFirst, CancellationToken.None));
        Ensure(stopped.Code == SharpLinkErrorCode.ConnectionClosed,
            "a client already stopped at Retry entry still takes precedence over an expired deadline");
    }

    private static async Task VerifyTimedRetryCallerCancellationAsync()
    {
        var clock = TimeProvider.System;
        await using var client = ClientBuilderTestHelper.Build(new TestClientTransportFactory(),
            builder => builder.UseTimeProvider(clock));
        using var caller = new CancellationTokenSource();
        var deadline = RpcDeadline.Create(TimeSpan.FromMinutes(1), clock);
        var wait = WaitForTimedRetryAsync(client, TimeSpan.FromSeconds(30), deadline, caller.Token);
        Ensure(!wait.IsCompleted, "independently cancellable timed Retry must be waiting");
        caller.Cancel();
        var canceled = await EnsureThrows<OperationCanceledException>(wait.WaitAsync(TimeSpan.FromSeconds(5)));
        Ensure(canceled.CancellationToken.IsCancellationRequested,
            "the caller cancellation path must remain distinct from client shutdown");
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "DelayRetryWithDeadlineAsync")]
    private static extern Task<bool> WaitForTimedRetryAsync(SharpLinkClient client, TimeSpan delay,
        RpcDeadline deadline, CancellationToken cancellationToken);

    [Test]
    public async Task LogicalInvocationShouldRemainActiveBetweenRetryAttempts()
    {
        var transport = new TestClientTransportFactory();
        var policy = new DelayingRetryPolicy(TimeSpan.MaxValue);
        await using var client = CreateRetryClient(transport, policy, maxAttempts: 2);
        await client.ConnectAsync();
        var prepared = await ClientInvokerTestHelper.PrepareAsync(client, transport);
        using var cancellation = new CancellationTokenSource();

        var invocation = ClientInvokerTestHelper.InvokeIdempotentUnaryAsync(
            client, cancellationToken: cancellation.Token, prepared: prepared).AsTask();
        var request = await WaitForBoundRequestAsync(transport, slot: 0);
        await InjectErrorAsync(transport, request, SharpLinkErrorCode.Unavailable);
        await policy.EvaluationStarted.WaitAsync(TimeSpan.FromSeconds(2));

        // Retry policy evaluation can start after the result is set but before
        // the receive loop releases the old attempt's capacity. A Pong from the
        // same receive loop fences that cleanup without advancing retry backoff.
        const long fenceTag = 0x52545259;
        var timestamp = new byte[sizeof(long)];
        BinaryPrimitives.WriteInt64LittleEndian(timestamp, fenceTag);
        await transport.Connection.InjectFrameAsync(
            ProtocolV2FrameType.Ping, ProtocolV2FrameFlags.None, 0, timestamp);
        var pong = await transport.Connection.WaitForSentFrame(ProtocolV2FrameType.Pong)
            .WaitAsync(TimeSpan.FromSeconds(2));
        Ensure(BinaryPrimitives.ReadInt64LittleEndian(pong.Payload) == fenceTag,
            "Pong must follow the retry attempt's response on the same receive loop");

        Ensure(client.ActiveClientCallCount == 0,
            "no connection-level attempt should remain active during retry backoff");
        Ensure(((ISharpLinkClientDrainInspector)client).ActiveCallCount == 1,
            "the complete logical invocation must remain visible between retry attempts");

        cancellation.Cancel();
        await EnsureThrows<OperationCanceledException>(invocation);
        Ensure(((ISharpLinkClientDrainInspector)client).ActiveCallCount == 0,
            "the logical invocation count must be released after cancellation");
    }

    [Test]
    public async Task HugeBuiltInJitteredRetryDelayShouldRemainCancellable()
    {
        for (var iteration = 0; iteration < 32; iteration++)
        {
            var provider = new ManualTimeProvider();
            var transport = new TestClientTransportFactory();
            await using var client = ClientBuilderTestHelper.Build(transport, builder =>
            {
                builder.UseTimeProvider(provider);
                builder.DisableRequestTimeout();
                builder.UseRetry(options =>
                {
                    options.MaxAttempts = 2;
                    options.InitialBackoff = TimeSpan.MaxValue;
                    options.MaxBackoff = TimeSpan.MaxValue;
                    options.JitterRatio = 1;
                });
            });
            await client.ConnectAsync();
            var prepared = await ClientInvokerTestHelper.PrepareAsync(client, transport);
            while (provider.ActiveTimerCount == 0)
                await Task.Yield();
            var baselineTimerCount = provider.ActiveTimerCount;

            var invocation = ClientInvokerTestHelper.InvokeIdempotentUnaryAsync(client, prepared: prepared).AsTask();
            var request = await WaitForBoundRequestAsync(transport, slot: 0);
            await InjectErrorAsync(transport, request, SharpLinkErrorCode.Unavailable);
            while (provider.ActiveTimerCount <= baselineTimerCount)
                await Task.Yield();

            var stop = client.StopAsync().AsTask();
            var exception = await EnsureThrows<SharpLinkException>(invocation);
            await stop.WaitAsync(TimeSpan.FromSeconds(2));
            Ensure(exception.Code == SharpLinkErrorCode.ConnectionClosed,
                $"huge jittered retry delay cancellation iteration {iteration}");
        }
    }

    [Test]
    public async Task RetryDelayBeyondDeadlineShouldNotOverflow()
    {
        var provider = new ManualTimeProvider();
        var transport = new TestClientTransportFactory();
        var policy = new HugeDelayPolicy();
        await using var client = ClientBuilderTestHelper.Build(transport, builder =>
        {
            builder.UseTimeProvider(provider);
            ConfigureRetry(builder, RetryOptions(2, TimeSpan.Zero));
            builder.UseRetryPolicy(policy);
            builder.UseRequestTimeout(TimeSpan.FromSeconds(5));
        });
        await client.ConnectAsync();
        var prepared = await ClientInvokerTestHelper.PrepareAsync(client, transport);

        var invocation = ClientInvokerTestHelper.InvokeIdempotentUnaryAsync(client, prepared: prepared).AsTask();
        var request = await WaitForBoundRequestAsync(transport, slot: 0);
        await InjectErrorAsync(transport, request, SharpLinkErrorCode.Unavailable);
        await policy.EvaluationStarted.WaitAsync(TimeSpan.FromSeconds(2));
        provider.Advance(TimeSpan.FromSeconds(5));

        var exception = await EnsureThrows<SharpLinkException>(invocation);
        Ensure(exception.Code == SharpLinkErrorCode.DeadlineExceeded,
            "oversized retry delay must remain bounded by the frozen deadline without overflowing");
        Ensure(policy.Count == 1, "custom retry policy should be evaluated once");
    }

    [Test]
    public async Task RetryShouldRunInterceptorOnceAndRejectInvalidCustomPolicyDelay()
    {
        var transport = new TestClientTransportFactory();
        var interceptor = new CountingInterceptor();
        var invalidPolicy = new NegativeDelayPolicy();
        await using var client = ClientBuilderTestHelper.Build(transport, builder =>
        {
            builder.AddInterceptor(interceptor);
            ConfigureRetry(builder, RetryOptions(2, TimeSpan.Zero));
            builder.UseRetryPolicy(invalidPolicy);
        });
        await client.ConnectAsync();
        var prepared = await ClientInvokerTestHelper.PrepareAsync(client, transport);

        var invocation = ClientInvokerTestHelper.InvokeIdempotentUnaryAsync(client, prepared: prepared).AsTask();
        var request = await WaitForBoundRequestAsync(transport, slot: 0);
        await InjectErrorAsync(transport, request, SharpLinkErrorCode.Unavailable);
        var error = await EnsureThrows<SharpLinkException>(invocation);

        Ensure(error.Code == SharpLinkErrorCode.FailedPrecondition, "negative delay rejected");
        Ensure(interceptor.Count == 1, "interceptor runs once for logical call");
        Ensure(invalidPolicy.Count == 1, "custom policy receives failed attempt");
    }

    [Test]
    public async Task RetryShouldExcludeTriedEndpointsThenResetAfterAllCandidates()
    {
        var first = new TestClientTransportFactory();
        var second = new TestClientTransportFactory();
        var endpoints = new[]
        {
            new StaticEndpointConfiguration(Endpoint("first", 5001), first),
            new StaticEndpointConfiguration(Endpoint("second", 5002), second)
        };
        await using var client = ClientBuilderTestHelper.BuildStatic(endpoints, builder =>
        {
            // Each test factory owns a single pipe. Exercise endpoint selection, not pool expansion.
            builder.UseCluster(options =>
            {
                options.MaxConnections = 2;
                options.MaxConnectionsPerEndpoint = 1;
            });
            builder.UseEndpointSelector(new FirstAvailableSelector());
            ConfigureRetry(builder, RetryOptions(3, TimeSpan.Zero));
        });
        await client.ConnectAsync();
        await WaitForReadyConnectionCountAsync(client, 2);
        var prepared = await ClientInvokerTestHelper.PrepareAsync(client, first, second);

        var invocation = ClientInvokerTestHelper.InvokeIdempotentUnaryAsync(client, prepared: prepared).AsTask();
        var firstAttempt = await WaitForBoundRequestAsync(first, slot: 0);
        await InjectErrorAsync(first, firstAttempt, SharpLinkErrorCode.Unavailable);
        var secondAttempt = await WaitForBoundRequestAsync(second, slot: 1);
        await InjectErrorAsync(second, secondAttempt, SharpLinkErrorCode.Unavailable);
        var thirdAttempt = await WaitForBoundRequestAsync(first, slot: 0);
        await first.Connection.InjectInt32ResponseAsync(unchecked((long)thirdAttempt.RequestId));

        Ensure(await invocation == 0, "candidate reset third attempt result");

        var nextInvocation = ClientInvokerTestHelper.InvokeIdempotentUnaryAsync(client, prepared: prepared).AsTask();
        var nextFirstAttempt = await WaitForBoundRequestAsync(first, slot: 0);
        await first.Connection.InjectInt32ResponseAsync(unchecked((long)nextFirstAttempt.RequestId));
        Ensure(await nextInvocation == 0, "a new logical call starts with an empty exclusion mask");

        Ensure(first.ConnectCount == 1 && second.ConnectCount == 1,
            "both logical calls must reuse the two prepared endpoint connections");

        await VerifyDynamicTopologyChangeBetweenAttemptsAsync();
    }

    [Test]
    public async Task EndpointAdmissionShouldRejectOneCandidateAndReportTheSelectedAttemptOnce()
    {
        var first = new TestClientTransportFactory();
        var second = new TestClientTransportFactory();
        var policy = new RejectFirstEndpointPolicy();
        var endpoints = new[]
        {
            new StaticEndpointConfiguration(Endpoint("first", 5001), first),
            new StaticEndpointConfiguration(Endpoint("second", 5002), second)
        };
        await using var client = ClientBuilderTestHelper.BuildStatic(endpoints, builder =>
        {
            builder.UseCluster(_ => { });
            builder.UseEndpointSelector(new FirstAvailableSelector());
            builder.UseEndpointAdmission(policy);
        });
        await client.ConnectAsync();
        await WaitForReadyConnectionCountAsync(client, 2);
        var prepared = await ClientInvokerTestHelper.PrepareAsync(client, first, second);

        var invocation = ClientInvokerTestHelper.InvokeUnaryAsync(client, prepared: prepared).AsTask();
        var request = await WaitForBoundRequestAsync(second, slot: 1, methodId: 2);
        await second.Connection.InjectInt32ResponseAsync(unchecked((long)request.RequestId));

        Ensure(await invocation == 0, "admitted endpoint response");
        Ensure(policy.AcquireCount == 2, "both candidates evaluated");
        Ensure(policy.ReportCount == 1, $"only selected endpoint reported: {policy.ReportCount}");
        Ensure(policy.LastOutcome.Endpoint.Endpoint.Id == "second", "selected endpoint report identity");
        Ensure(policy.LastOutcome.Kind == SharpLinkEndpointOutcomeKind.Success, "selected endpoint report outcome");
        Ensure(!await first.Connection.TryWaitForSentPacket(
            ProtocolV2FrameType.Request, TimeSpan.FromMilliseconds(100)), "rejected endpoint has no request");

        client.UpdateRetryPolicy(RetryOptions(2, TimeSpan.Zero)).RequirePublished();
        var deniesBothOnce = new RejectInitialAcquisitionsPolicy(denied: 2);
        client.UpdateEndpointAdmissionPolicy(deniesBothOnce).RequirePublished();
        var retry = ClientInvokerTestHelper.InvokeIdempotentUnaryAsync(client, prepared: prepared).AsTask();
        var admitted = await WaitForBoundRequestAsync(first, slot: 0);
        await first.Connection.InjectInt32ResponseAsync(unchecked((long)admitted.RequestId));
        Ensure(await retry == 0 && deniesBothOnce.Acquires == 3 && deniesBothOnce.Reports == 1 &&
            deniesBothOnce.ReportToken == 3 && deniesBothOnce.Outcome.ResponseObserved &&
            deniesBothOnce.Outcome.Kind == SharpLinkEndpointOutcomeKind.Success,
            "the first selection denies both candidates; only the admitted retry obtains a lease and reports");

        var deniesEveryCandidate = new RejectInitialAcquisitionsPolicy(int.MaxValue);
        client.UpdateEndpointAdmissionPolicy(deniesEveryCandidate).RequirePublished();
        var terminal = await EnsureThrows<SharpLinkException>(
            ClientInvokerTestHelper.InvokeIdempotentUnaryAsync(client, prepared: prepared).AsTask());
        Ensure(terminal.Code == SharpLinkErrorCode.Unavailable &&
            terminal.Message == "No SharpLink endpoint connection is ready." &&
            deniesEveryCandidate.Acquires == 4 && deniesEveryCandidate.Reports == 0,
            "the two exhausted selections retain the original terminal error and never report a denied lease");
    }

    [Test]
    public async Task RetryShouldHonorAdmissionRetryAfterBeforeTheNextAttempt()
    {
        var transport = new TestClientTransportFactory();
        var admission = new RejectOnceWithRetryAfterPolicy(TimeSpan.FromMilliseconds(100));
        await using var client = ClientBuilderTestHelper.BuildEndpoint(
            Endpoint("first", 5001), transport, builder =>
            {
                ConfigureRetry(builder, RetryOptions(2, TimeSpan.Zero));
                builder.UseEndpointAdmission(admission);
            });
        await client.ConnectAsync();
        var prepared = await ClientInvokerTestHelper.PrepareAsync(client, transport);

        var started = Stopwatch.GetTimestamp();
        var invocation = ClientInvokerTestHelper.InvokeIdempotentUnaryAsync(client, prepared: prepared).AsTask();
        var request = await WaitForBoundRequestAsync(transport, slot: 0);
        Ensure(Stopwatch.GetElapsedTime(started) >= TimeSpan.FromMilliseconds(75),
            "retry must wait for the admission retry delay rather than consume the next attempt immediately");
        await transport.Connection.InjectInt32ResponseAsync(unchecked((long)request.RequestId));

        Ensure(await invocation == 0, "admitted retry result");
        Ensure(admission.AcquireCount == 2, "admission should be retried once after its requested delay");
        Ensure(admission.ReportCount == 1, "only the admitted retry should report");

        var rejects = new RejectFirstEndpointPolicy();
        var retry = new RecordingRetryPolicy();
        client.UpdateEndpointAdmissionPolicy(rejects).RequirePublished();
        client.UpdateRetryPolicy(retry, RetryOptions(2, TimeSpan.Zero)).RequirePublished();
        var failure = await EnsureThrows<SharpLinkException>(
            ClientInvokerTestHelper.InvokeIdempotentUnaryAsync(client, prepared: prepared).AsTask());
        var laterFailure = await EnsureThrows<SharpLinkException>(
            ClientInvokerTestHelper.InvokeIdempotentUnaryAsync(client, prepared: prepared).AsTask());
        Ensure(failure.Code == SharpLinkErrorCode.Unavailable &&
            failure.Message == "The configured endpoint admission policy rejected the endpoint." &&
            laterFailure.Code == failure.Code && laterFailure.Message == failure.Message &&
            !ReferenceEquals(failure, laterFailure), "exhaustion returns a fresh local Unavailable");
        Ensure(retry.Count == 2 && retry.LastContext is
        { Attempt: 1, ErrorCode: SharpLinkErrorCode.Unavailable, ResponseObserved: false },
            "each rejected call offers its first local error to the policy");
        Ensure(rejects.AcquireCount == 4 && rejects.ReportCount == 0,
            "rejected attempts never own a lease");

        client.UpdateRetryPolicy(RetryOptions(2, TimeSpan.Zero)).RequirePublished();
        var previousFailure = laterFailure;
        for (var i = 0; i < 2; i++)
        {
            var defaultFailure = await EnsureThrows<SharpLinkException>(
                ClientInvokerTestHelper.InvokeIdempotentUnaryAsync(client, prepared: prepared).AsTask());
            Ensure(defaultFailure.Code == failure.Code && defaultFailure.Message == failure.Message &&
                !ReferenceEquals(previousFailure, defaultFailure),
                "each built-in exhaustion preserves the local terminal with a fresh exception");
            previousFailure = defaultFailure;
        }
        Ensure(retry.Count == 2, "built-in retry must not consult the replaced policy");
        Ensure(rejects.AcquireCount == 8 && rejects.ReportCount == 0,
            "the built-in attempts also reject without acquiring a reportable lease");
        Ensure(client.ActiveClientCallCount == 0 && ((ISharpLinkClientDrainInspector)client).ActiveCallCount == 0 &&
            !await transport.Connection.TryWaitForSentPacket(ProtocolV2FrameType.Request, TimeSpan.FromMilliseconds(100)),
            "local exhaustion releases the invocation without sending a request");
    }

    [Test]
    public async Task RetryShouldNotDelayUntriedEndpointsAfterAnAdmittedAttemptFails()
    {
        var first = new TestClientTransportFactory();
        var second = new TestClientTransportFactory();
        var third = new TestClientTransportFactory();
        var endpoints = new[]
        {
            new StaticEndpointConfiguration(Endpoint("first", 5001), first),
            new StaticEndpointConfiguration(Endpoint("second", 5002), second),
            new StaticEndpointConfiguration(Endpoint("third", 5003), third)
        };
        await using var client = ClientBuilderTestHelper.BuildStatic(endpoints, builder =>
        {
            builder.UseCluster(options =>
            {
                options.MinReadyEndpoints = 3;
                options.MaxConnections = 3;
            });
            builder.UseEndpointSelector(new FirstUnexcludedSelector());
            ConfigureRetry(builder, RetryOptions(2, TimeSpan.Zero));
            builder.UseEndpointAdmission(new RejectFirstEndpointWithDelayPolicy(TimeSpan.FromSeconds(30)));
        });
        await client.ConnectAsync();
        await WaitForReadyConnectionCountAsync(client, 3);
        var prepared = await ClientInvokerTestHelper.PrepareAsync(client, first, second, third);

        var invocation = ClientInvokerTestHelper.InvokeIdempotentUnaryAsync(client, prepared: prepared).AsTask();
        var secondRequest = await WaitForBoundRequestAsync(second, slot: 1);
        await InjectErrorAsync(second, secondRequest, SharpLinkErrorCode.Unavailable);
        var thirdRequest = await WaitForBoundRequestAsync(third, slot: 2);
        await third.Connection.InjectInt32ResponseAsync(unchecked((long)thirdRequest.RequestId));

        Ensure(await invocation == 0, "untried endpoint retry response");
    }

    private static async Task VerifyDynamicTopologyChangeBetweenAttemptsAsync()
    {
        var first = new TestClientTransportFactory();
        var second = new TestClientTransportFactory();
        var firstEndpoint = Endpoint("first", 5001);
        var secondEndpoint = Endpoint("second", 5002);
        var initial = new SharpLinkEndpointSnapshot(1, [firstEndpoint, secondEndpoint]);
        var update = new TaskCompletionSource<SharpLinkEndpointSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var applied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resolver = new DelegateSharpLinkEndpointResolver(_ => ValueTask.FromResult(initial), WatchAsync);
        await using var client = ClientBuilderTestHelper.BuildDynamic(
            resolver,
            endpoint => endpoint.Id == firstEndpoint.Id ? first : second,
            builder =>
            {
                builder.UseCluster(options =>
                {
                    options.MinReadyEndpoints = 2;
                    options.MaxConnections = 2;
                    options.MaxConnectionsPerEndpoint = 1;
                });
                builder.UseEndpointSelector(new FirstAvailableSelector());
                ConfigureRetry(builder, RetryOptions(2, TimeSpan.Zero));
            });
        await client.ConnectAsync();
        await WaitForReadyConnectionCountAsync(client, 2);
        var prepared = await ClientInvokerTestHelper.PrepareAsync(client, first, second);

        var invocation = ClientInvokerTestHelper.InvokeIdempotentUnaryAsync(client, prepared: prepared).AsTask();
        var firstAttempt = await WaitForBoundRequestAsync(first, slot: 0);
        // An attribute change republishes endpoint selection while preserving both prepared connections.
        var updatedFirst = new SharpLinkEndpoint
        {
            Id = firstEndpoint.Id,
            Address = firstEndpoint.Address,
            Attributes = new Dictionary<string, string> { ["zone"] = "updated" }
        };
        update.SetResult(new SharpLinkEndpointSnapshot(2, [updatedFirst, secondEndpoint]));
        await applied.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Ensure(!invocation.IsCompleted && client.ReadyConnectionCount == 2,
            "both endpoints remain ready while the first attempt is pending");
        await InjectErrorAsync(first, firstAttempt, SharpLinkErrorCode.Unavailable);

        var secondAttempt = await WaitForBoundRequestAsync(first, slot: 0);
        await first.Connection.InjectInt32ResponseAsync(unchecked((long)secondAttempt.RequestId));
        Ensure(await invocation == 0, "the new snapshot starts with an empty exclusion mask");

        async IAsyncEnumerable<SharpLinkEndpointSnapshot> WatchAsync(
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            yield return await update.Task.WaitAsync(cancellationToken);
            applied.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
    }

    private static async Task<ProtocolV2FrameHeader> WaitForBoundRequestAsync(
        TestClientTransportFactory transport, int slot, long methodId = 4)
    {
        var frame = await transport.Connection.WaitForSentFrame(ProtocolV2FrameType.Request)
            .WaitAsync(TimeSpan.FromSeconds(5));
        Ensure(BinaryPrimitives.ReadUInt64LittleEndian(frame.Payload) ==
               TestTransportConnection.FixtureRoute(slot, methodId).RawValue,
            "the selected connection must emit its own negotiated method route");
        return frame.Header;
    }
}
