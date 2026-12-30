using SharpLink.Abstractions;
using SharpLink.Client;
using SharpLink.Sdk;
using SharpLink.UnitTests.Runtime;
using static SharpLink.UnitTests.Client.SharpLinkClientRetrySharedSupport;

namespace SharpLink.UnitTests.Client;

[NotInParallel]
public sealed class SharpLinkClientRuntimeRetryPolicyTests
{
    [Test]
    public async Task BuiltInUpdateShouldOnlyAffectFutureLogicalCalls()
    {
        var transport = new TestClientTransportFactory();
        await using var client = ClientBuilderTestHelper.Build(transport, builder =>
            ConfigureRetry(builder, RetryOptions(2, TimeSpan.Zero)));
        await client.ConnectAsync();

        var prepared = await ClientInvokerTestHelper.PrepareAsync(client, transport);
        var oldGenerationCall = ClientInvokerTestHelper.InvokeIdempotentUnaryAsync(client, prepared).AsTask();
        var oldFirst = await transport.Connection.WaitForSentPacket(ProtocolV2FrameType.Request);

        client.UpdateRetry(RetryOptions(1, TimeSpan.Zero)).RequirePublished();
        await InjectErrorAsync(transport, oldFirst, SharpLinkErrorCode.Unavailable);
        var oldSecond = await transport.Connection.WaitForSentPacket(ProtocolV2FrameType.Request);
        await transport.Connection.InjectInt32ResponseAsync(unchecked((long)oldSecond.RequestId));
        Ensure(await oldGenerationCall == 0,
            "in-flight logical call must retain the captured two-attempt generation");

        var newGenerationCall = ClientInvokerTestHelper.InvokeIdempotentUnaryAsync(client, prepared).AsTask();
        var newFirst = await transport.Connection.WaitForSentPacket(ProtocolV2FrameType.Request);
        await InjectErrorAsync(transport, newFirst, SharpLinkErrorCode.Unavailable);
        var failure = await EnsureThrows<SharpLinkException>(newGenerationCall);
        Ensure(failure.Code == SharpLinkErrorCode.Unavailable,
            "later logical call should expose the first failure under max-attempts one");
        Ensure(!await transport.Connection.TryWaitForSentPacket(
            ProtocolV2FrameType.Request,
            TimeSpan.FromMilliseconds(100)),
            "later logical call must not retry under the new generation");

        // Exercise direct disabled -> enabled -> disabled publication without
        // changing discovery census. The already-started disabled call must
        // not pick up the newly enabled generation or enter the pooled loop.
        client.DisableRetry().RequirePublished();
        var disabled = ClientInvokerTestHelper.InvokeIdempotentUnaryAsync(client, prepared).AsTask();
        var disabledFirst = await transport.Connection.WaitForSentPacket(ProtocolV2FrameType.Request);
        client.UpdateRetry(RetryOptions(2, TimeSpan.Zero)).RequirePublished();
        await InjectErrorAsync(transport, disabledFirst, SharpLinkErrorCode.Unavailable);
        var disabledError = await EnsureThrows<SharpLinkException>(disabled);
        Ensure(disabledError.Code == SharpLinkErrorCode.Unavailable, "captured disabled call fails once");
        Ensure(!await transport.Connection.TryWaitForSentPacket(
            ProtocolV2FrameType.Request, TimeSpan.FromMilliseconds(100)), "captured disabled call does not retry");
        await VerifyCallOwnersReleasedAsync("captured disabled call");

        var enabled = ClientInvokerTestHelper.InvokeIdempotentUnaryAsync(client, prepared).AsTask();
        var enabledFirst = await transport.Connection.WaitForSentPacket(ProtocolV2FrameType.Request);
        client.DisableRetry().RequirePublished();
        await InjectErrorAsync(transport, enabledFirst, SharpLinkErrorCode.Unavailable);
        var enabledSecond = await transport.Connection.WaitForSentPacket(ProtocolV2FrameType.Request);
        await transport.Connection.InjectInt32ResponseAsync(unchecked((long)enabledSecond.RequestId));
        Ensure(await enabled == 0, "captured enabled call retries after disable");
        await VerifyCallOwnersReleasedAsync("captured enabled call");

        var finalDisabled = ClientInvokerTestHelper.InvokeIdempotentUnaryAsync(client, prepared).AsTask();
        var finalRequest = await transport.Connection.WaitForSentPacket(ProtocolV2FrameType.Request);
        await transport.Connection.InjectInt32ResponseAsync(unchecked((long)finalRequest.RequestId));
        Ensure(await finalDisabled == 0, "future disabled call succeeds directly");
        await VerifyCallOwnersReleasedAsync("final disabled call");

        // Do not consume a completed public disabled result until another
        // enabled invocation has completed. Switching generations must not
        // release that public value back into a pool prematurely.
        var lateDisabled = ClientInvokerTestHelper.InvokeIdempotentUnaryAsync(client, prepared);
        var lateRequest = await transport.Connection.WaitForSentPacket(ProtocolV2FrameType.Request);
        Ensure(!lateDisabled.IsCompleted, "disabled call is genuinely pending");
        await transport.Connection.InjectInt32ResponseAsync(unchecked((long)lateRequest.RequestId), 17);
        Ensure(System.Threading.SpinWait.SpinUntil(
            () => lateDisabled.IsCompleted && ((ISharpLinkClientDrainInspector)client).ActiveCallCount == 0 &&
                  client.ActiveClientCallCount == 0, TimeSpan.FromSeconds(5)),
            "disabled completion releases both owners before public consumption");

        client.UpdateRetry(RetryOptions(2, TimeSpan.Zero)).RequirePublished();
        var following = ClientInvokerTestHelper.InvokeIdempotentUnaryAsync(client, prepared).AsTask();
        var followingRequest = await transport.Connection.WaitForSentPacket(ProtocolV2FrameType.Request);
        await transport.Connection.InjectInt32ResponseAsync(unchecked((long)followingRequest.RequestId), 23);
        Ensure(await following == 23, "following enabled call returns its own result");
        Ensure(await lateDisabled == 17, "deferred disabled public result remains valid");
        await VerifyCallOwnersReleasedAsync("following enabled call");

        client.DisableRetry().RequirePublished();
        using var cancellation = new CancellationTokenSource();
        var canceledDisabled = ClientInvokerTestHelper.InvokeIdempotentUnaryAsync(
            client, prepared, cancellationToken: cancellation.Token).AsTask();
        _ = await transport.Connection.WaitForSentPacket(ProtocolV2FrameType.Request);
        cancellation.Cancel();
        _ = await EnsureThrows<OperationCanceledException>(canceledDisabled);
        await VerifyCallOwnersReleasedAsync("canceled disabled call");

        Task VerifyCallOwnersReleasedAsync(string stage)
        {
            Ensure(((ISharpLinkClientDrainInspector)client).ActiveCallCount == 0,
                $"{stage} releases logical ownership before the result is observed");

            // PendingRequestTable publishes the result before releasing the connection's call slot.
            return SharpLinkClientLifecycleSharedSupport.WaitUntilAsync(
                () => client.ActiveClientCallCount == 0,
                () => $"{stage} left {client.ActiveClientCallCount} active physical calls",
                TimeSpan.FromSeconds(5));
        }
    }

    [Test]
    public async Task InterceptorSuspensionShouldRetainCapturedRetryGeneration()
    {
        var transport = new TestClientTransportFactory();
        var interceptor = new OneShotSuspendingInterceptor();
        await using var client = ClientBuilderTestHelper.Build(transport, builder =>
        {
            ConfigureRetry(builder, RetryOptions(2, TimeSpan.Zero));
            builder.AddInterceptor(interceptor);
        });
        await client.ConnectAsync();

        var prepared = await ClientInvokerTestHelper.PrepareAsync(client, transport);
        var invocation = ClientInvokerTestHelper.InvokeIdempotentUnaryAsync(client, prepared).AsTask();
        await interceptor.Entered.WaitAsync(TimeSpan.FromSeconds(2));

        Ensure(client.DisableRetry().Succeeded,
            "typed disable should publish for future logical calls");
        interceptor.Release();

        var first = await transport.Connection.WaitForSentPacket(ProtocolV2FrameType.Request);
        await InjectErrorAsync(transport, first, SharpLinkErrorCode.Unavailable);
        var second = await transport.Connection.WaitForSentPacket(ProtocolV2FrameType.Request);
        await transport.Connection.InjectInt32ResponseAsync(unchecked((long)second.RequestId));
        Ensure(await invocation == 0,
            "logical call suspended inside an interceptor must retain its pre-disable retry generation");

        var later = ClientInvokerTestHelper.InvokeIdempotentUnaryAsync(client, prepared).AsTask();
        var laterFirst = await transport.Connection.WaitForSentPacket(ProtocolV2FrameType.Request);
        await InjectErrorAsync(transport, laterFirst, SharpLinkErrorCode.Unavailable);
        _ = await EnsureThrows<SharpLinkException>(later);
        Ensure(!await transport.Connection.TryWaitForSentPacket(
            ProtocolV2FrameType.Request,
            TimeSpan.FromMilliseconds(100)),
            "future logical call should observe disabled retries");
    }

    [Test]
    public async Task UpdateBetweenAttemptsShouldNotMutateCurrentCustomLoop()
    {
        var timeProvider = new RetryDelayTimeProvider();
        var transport = new TestClientTransportFactory();
        var policy = new RecordingDelayPolicy(TimeSpan.FromSeconds(1));
        await using var client = ClientBuilderTestHelper.Build(transport, builder =>
        {
            builder.UseTimeProvider(timeProvider);
            builder.DisableRequestTimeout();
        });
        var control = (ISharpLinkClientRetryControl)client;
        Ensure(control.UpdateRetryPolicy(policy, RetryOptions(2, TimeSpan.Zero)).Succeeded,
            "direct typed capability must publish the custom policy and its explicit bounds");
        await client.ConnectAsync();

        var prepared = await ClientInvokerTestHelper.PrepareAsync(client, transport);
        var invocation = ClientInvokerTestHelper.InvokeIdempotentUnaryAsync(client, prepared).AsTask();
        var first = await transport.Connection.WaitForSentPacket(ProtocolV2FrameType.Request);
        await InjectErrorAsync(transport, first, SharpLinkErrorCode.Unavailable);
        // Policy evaluation publishes before Task.Delay creates its timer. Advancing
        // that early can leave the real retry due one manual second in the future.
        await timeProvider.RetryTimerRegistered.WaitAsync(TimeSpan.FromSeconds(2));

        client.DisableRetry().RequirePublished();
        timeProvider.Advance(TimeSpan.FromSeconds(1));

        var second = await transport.Connection.WaitForSentPacket(ProtocolV2FrameType.Request);
        await transport.Connection.InjectInt32ResponseAsync(unchecked((long)second.RequestId));
        Ensure(await invocation == 0,
            "policy update between attempts must not alter the captured retry loop");
        Ensure(policy.Count == 1, "captured custom policy should evaluate exactly once");

        var later = ClientInvokerTestHelper.InvokeIdempotentUnaryAsync(client, prepared).AsTask();
        var laterFirst = await transport.Connection.WaitForSentPacket(ProtocolV2FrameType.Request);
        await InjectErrorAsync(transport, laterFirst, SharpLinkErrorCode.Unavailable);
        _ = await EnsureThrows<SharpLinkException>(later);
        Ensure(!await transport.Connection.TryWaitForSentPacket(
            ProtocolV2FrameType.Request,
            TimeSpan.FromMilliseconds(100)),
            "future logical call should observe the disabled generation");
    }

    [Test]
    public async Task AdvanceBeforeRetryTimerRegistrationShouldLeaveTheRetryPending()
    {
        var timeProvider = new RetryDelayTimeProvider();
        var transport = new TestClientTransportFactory();
        var policy = new RecordingDelayPolicy(TimeSpan.FromSeconds(1));
        timeProvider.BeforeRetryTimerRegistration = () =>
        {
            Ensure(policy.EvaluationStarted.IsCompleted,
                "policy evaluation is visible before the retry timer is registered");
            // Force the old fixture's allowed ordering without a sleep or a blocked
            // ThreadPool worker: its only Advance wins immediately before registration.
            timeProvider.Advance(TimeSpan.FromSeconds(1));
        };
        await using var client = ClientBuilderTestHelper.Build(transport, builder =>
        {
            builder.UseTimeProvider(timeProvider);
            builder.DisableRequestTimeout();
        });
        client.UpdateRetryPolicy(policy, RetryOptions(2, TimeSpan.Zero)).RequirePublished();
        await client.ConnectAsync();

        var prepared = await ClientInvokerTestHelper.PrepareAsync(client, transport);
        using var cancellation = new CancellationTokenSource();
        var invocation = ClientInvokerTestHelper.InvokeIdempotentUnaryAsync(
            client, prepared, cancellationToken: cancellation.Token).AsTask();
        try
        {
            var first = await transport.Connection.WaitForSentPacket(ProtocolV2FrameType.Request);
            await InjectErrorAsync(transport, first, SharpLinkErrorCode.Unavailable);
            await timeProvider.RetryTimerRegistered.WaitAsync(TimeSpan.FromSeconds(2));
            try
            {
                Ensure(timeProvider.GetTimestamp() == TimeSpan.TicksPerSecond &&
                       timeProvider.EarliestTimerTimestamp == 2 * TimeSpan.TicksPerSecond,
                    "the premature advance leaves the newly registered retry due at manual second two");
                Ensure(!await transport.Connection.TryWaitForSentPacket(
                    ProtocolV2FrameType.Request, TimeSpan.FromMilliseconds(100)),
                    "the original single clock advance cannot release a subsequently registered retry");
                Ensure(!invocation.IsCompleted && policy.Count == 1,
                    "the captured logical call is waiting for its retry timer, not another policy evaluation");
            }
            finally
            {
                timeProvider.Advance(TimeSpan.FromSeconds(1));
            }
            var second = await transport.Connection.WaitForSentPacket(ProtocolV2FrameType.Request);
            await transport.Connection.InjectInt32ResponseAsync(unchecked((long)second.RequestId));
            Ensure(await invocation == 0, "advancing after registration releases the original captured loop");
        }
        finally
        {
            cancellation.Cancel();
            try { await invocation.WaitAsync(TimeSpan.FromSeconds(2)); }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        }
    }

    [Test]
    public async Task BuiltInCustomAndDisabledTransitionsShouldPublishCompleteGenerations()
    {
        var transport = new TestClientTransportFactory();
        await using var client = ClientBuilderTestHelper.Build(transport);

        var retryControl = (ISharpLinkClientRetryControl)client;
        var initial = retryControl.GetRetryPolicySnapshot();
        Ensure(initial.Generation == 0 && !initial.Enabled &&
               initial.Kind == SharpLinkRetryPolicyKind.Disabled,
            "builder default should expose disabled generation zero");

        var options = new SingleReadRetryOptions();
        Ensure(client.UpdateRetry(options).Succeeded && options.AllReadOnce,
            "the typed facade must capture each original provider property exactly once");
        var builtIn = retryControl.GetRetryPolicySnapshot();
        Ensure(builtIn.Generation == 1 && builtIn.Kind == SharpLinkRetryPolicyKind.BuiltIn &&
               builtIn.MaxAttempts == 4 && builtIn.InitialBackoff == TimeSpan.FromMilliseconds(10),
            "built-in update should publish one complete copied generation");

        options.MaxAttempts = 1;
        Ensure(retryControl.GetRetryPolicySnapshot() == builtIn,
            "mutating the caller options object after publication must not alter the generation");

        var policy = new AlwaysRetryPolicy();
        client.UpdateRetryPolicy(policy, RetryOptions(2, TimeSpan.Zero)).RequirePublished();
        var custom = retryControl.GetRetryPolicySnapshot();
        Ensure(custom.Generation == 2 && custom.Kind == SharpLinkRetryPolicyKind.Custom &&
               custom.MaxAttempts == 2,
            "custom transition should atomically publish custom strategy and attempt bounds");

        var invalid = new SharpLinkRetryOptions
        {
            MaxAttempts = 0,
            InitialBackoff = TimeSpan.Zero,
            MaxBackoff = TimeSpan.Zero,
            JitterRatio = 0
        };
        Ensure(CaptureException(() => client.UpdateRetry(invalid)) is ArgumentOutOfRangeException,
            "invalid built-in candidate should be rejected before publication");
        Ensure(retryControl.GetRetryPolicySnapshot() == custom,
            "invalid candidate must leave the current custom generation unchanged");

        var getterFailure = new InvalidOperationException("retry options source failed");
        var failing = new SingleReadRetryOptions { GetterFailure = getterFailure };
        Ensure(ReferenceEquals(CaptureException(() => client.UpdateRetryPolicy(policy, failing)), getterFailure) &&
               retryControl.GetRetryPolicySnapshot() == custom,
            "a user options getter exception must propagate unchanged, without publication");

        client.DisableRetry().RequirePublished();
        var disabled = retryControl.GetRetryPolicySnapshot();
        Ensure(disabled.Generation == 3 && disabled.Kind == SharpLinkRetryPolicyKind.Disabled &&
               !disabled.Enabled,
            "disable should publish one complete disabled generation");
        client.DisableRetry().RequirePublished();
        Ensure(retryControl.GetRetryPolicySnapshot() == disabled,
            "idempotent disable should not manufacture another generation");
    }

    [Test]
    public async Task DualRoleRetryProviderShouldUseTheSelectedPolicyAndAttemptLimit()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var transport = new TestClientTransportFactory();
        await using var client = ClientBuilderTestHelper.Build(transport);
        ISharpLinkClientRetryControl control = client;
        var provider = new DualRoleRetryProvider();
        await client.ConnectAsync(ct);
        var prepared = await ClientInvokerTestHelper.PrepareAsync(client, transport).WaitAsync(ct);

        client.UpdateRetry(provider).RequirePublished();
        await ExhaustAttemptsAsync(SharpLinkRetryPolicyKind.BuiltIn, 2, expectedEvaluations: 0);

        client.UpdateRetryPolicy(provider).RequirePublished();
        await ExhaustAttemptsAsync(SharpLinkRetryPolicyKind.Custom, 3, expectedEvaluations: 2);

        control.UpdateRetry(provider).RequirePublished();
        Ensure(control.GetRetryPolicySnapshot() is { Kind: SharpLinkRetryPolicyKind.BuiltIn, MaxAttempts: 2 },
            "the direct options update should replace the custom policy");
        control.UpdateRetryPolicy(provider).RequirePublished();
        Ensure(control.GetRetryPolicySnapshot() is { Kind: SharpLinkRetryPolicyKind.Custom, MaxAttempts: 3 },
            "the direct policy update should use default limits even when the policy also provides options");

        client.UpdateRetryPolicy(provider, provider).RequirePublished();
        var limited = control.GetRetryPolicySnapshot();
        var facadeError = CaptureException(() => client.UpdateRetryPolicy(provider, null!));
        var controlError = CaptureException(() => control.UpdateRetryPolicy(provider, null!));
        Ensure(facadeError is ArgumentNullException { ParamName: "limits" } &&
               controlError is ArgumentNullException { ParamName: "limits" } &&
               control.GetRetryPolicySnapshot() == limited,
            "null limits must be rejected without reverting to the default limit");
        await ExhaustAttemptsAsync(SharpLinkRetryPolicyKind.Custom, 2, expectedEvaluations: 1);

        async Task ExhaustAttemptsAsync(SharpLinkRetryPolicyKind kind, int attempts, int expectedEvaluations)
        {
            var snapshot = control.GetRetryPolicySnapshot();
            Ensure(snapshot.Kind == kind && snapshot.MaxAttempts == attempts, $"unexpected retry snapshot: {snapshot}");
            var before = provider.Evaluations;
            var call = ClientInvokerTestHelper.InvokeIdempotentUnaryAsync(client, prepared, cancellationToken: ct).AsTask();
            for (var attempt = 0; attempt < attempts; attempt++)
            {
                var request = await transport.Connection.WaitForSentPacket(ProtocolV2FrameType.Request).WaitAsync(ct);
                await InjectErrorAsync(transport, request, SharpLinkErrorCode.Unavailable);
            }
            var failure = await EnsureThrows<SharpLinkException>(call.WaitAsync(ct));
            Ensure(failure.Code == SharpLinkErrorCode.Unavailable && provider.Evaluations - before == expectedEvaluations,
                $"{kind} should stop after {attempts} attempts and consult the provider {expectedEvaluations} times");
        }
    }

    [Test]
    public async Task RuntimeCustomPolicyFailureShouldKeepExistingFailureMappingAndCleanup()
    {
        var transport = new TestClientTransportFactory();
        await using var client = ClientBuilderTestHelper.Build(transport);
        client.UpdateRetryPolicy(new ThrowingRetryPolicy(), RetryOptions(2, TimeSpan.Zero)).RequirePublished();
        await client.ConnectAsync();

        var prepared = await ClientInvokerTestHelper.PrepareAsync(client, transport);
        var invocation = ClientInvokerTestHelper.InvokeIdempotentUnaryAsync(client, prepared).AsTask();
        var first = await transport.Connection.WaitForSentPacket(ProtocolV2FrameType.Request);
        await InjectErrorAsync(transport, first, SharpLinkErrorCode.Unavailable);

        var failure = await EnsureThrows<SharpLinkException>(invocation);
        Ensure(failure.Code == SharpLinkErrorCode.FailedPrecondition,
            "runtime custom policy exception should retain FailedPrecondition mapping");
        Ensure(((ISharpLinkClientDrainInspector)client).ActiveCallCount == 0,
            "custom policy failure must release the logical invocation");
        Ensure(client.PendingCallCount == 0 && client.ActiveClientCallCount == 0,
            "custom policy failure must release pending and attempt state");
    }

    [Test]
    public async Task ConcurrentTransitionsAndStopShouldNotPublishTornOrLateGenerations()
    {
        var transport = new TestClientTransportFactory();
        var client = ClientBuilderTestHelper.Build(transport);
        var retryControl = (ISharpLinkClientRetryControl)client;
        try
        {
            var custom = new AlwaysRetryPolicy();
            Parallel.For(0, 96, index =>
            {
                switch (index % 3)
                {
                    case 0:
                        Ensure(client.UpdateRetry(RetryOptions(2 + index % 4, TimeSpan.Zero)).Succeeded,
                            "typed writer should publish while the lifecycle is open");
                        break;
                    case 1:
                        client.UpdateRetryPolicy(custom, RetryOptions(2, TimeSpan.Zero)).RequirePublished();
                        break;
                    default:
                        client.DisableRetry().RequirePublished();
                        break;
                }

                var snapshot = retryControl.GetRetryPolicySnapshot();
                Ensure(snapshot.Kind switch
                {
                    SharpLinkRetryPolicyKind.Disabled =>
                        !snapshot.Enabled && snapshot.MaxAttempts == 0,
                    SharpLinkRetryPolicyKind.BuiltIn or SharpLinkRetryPolicyKind.Custom =>
                        snapshot.Enabled && snapshot.MaxAttempts is >= 1 and <= 10,
                    _ => false
                }, "concurrent snapshot must expose one complete generation");
            });

            await client.StopAsync();
            var sealedSnapshot = retryControl.GetRetryPolicySnapshot();
            Ensure(client.UpdateRetry(RetryOptions(2, TimeSpan.Zero)).FailureCode ==
                   SharpLinkRuntimeConfigurationUpdateFailureCode.LifecycleClosed &&
                   client.UpdateRetryPolicy(custom).FailureCode ==
                   SharpLinkRuntimeConfigurationUpdateFailureCode.LifecycleClosed &&
                   client.UpdateRetryPolicy(custom, RetryOptions(2, TimeSpan.Zero)).FailureCode ==
                   SharpLinkRuntimeConfigurationUpdateFailureCode.LifecycleClosed &&
                   client.DisableRetry().FailureCode == SharpLinkRuntimeConfigurationUpdateFailureCode.LifecycleClosed &&
                   retryControl.GetRetryPolicySnapshot() == sealedSnapshot,
                "all valid typed operations must reject after Stop without publishing");
        }
        finally
        {
            await client.DisposeAsync();
        }
    }

    private sealed class DualRoleRetryProvider : ISharpLinkRetryOptions, ISharpLinkRetryPolicy
    {
        public int MaxAttempts => 2;
        public TimeSpan InitialBackoff => TimeSpan.Zero;
        public TimeSpan MaxBackoff => TimeSpan.Zero;
        public double JitterRatio => 0;
        internal int Evaluations { get; private set; }

        public SharpLinkRetryDecision Evaluate(in SharpLinkRetryContext context)
        {
            Evaluations++;
            return new(true, TimeSpan.Zero);
        }
    }

    private sealed class SingleReadRetryOptions : ISharpLinkRetryOptions
    {
        private readonly int[] _reads = new int[4];
        internal int MaxAttempts { get; set; } = 4;
        internal Exception? GetterFailure { get; init; }
        internal bool AllReadOnce => _reads[0] == 1 && _reads[1] == 1 && _reads[2] == 1 && _reads[3] == 1;

        int ISharpLinkRetryOptions.MaxAttempts => Read(0, MaxAttempts);
        public TimeSpan InitialBackoff => Read(1, TimeSpan.FromMilliseconds(10));
        public TimeSpan MaxBackoff => Read(2, TimeSpan.FromMilliseconds(20));
        public double JitterRatio => Read(3, 0.25);

        private T Read<T>(int index, T value)
        {
            if (GetterFailure is { } error)
                throw error;
            if (++_reads[index] != 1)
                throw new InvalidOperationException("a mutable source property was consumed twice");
            return value;
        }
    }

    private sealed class OneShotSuspendingInterceptor : ISharpLinkInterceptor
    {
        private readonly TaskCompletionSource _entered =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _remaining = 1;

        internal Task Entered => _entered.Task;
        internal void Release() => _release.TrySetResult();

        public async ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
            TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
        {
            if (Interlocked.Exchange(ref _remaining, 0) != 0)
            {
                _entered.TrySetResult();
                await _release.Task.ConfigureAwait(false);
            }
            return await next.InvokeAsync(request).ConfigureAwait(false);
        }
    }

    private sealed class RetryDelayTimeProvider : TimeProvider
    {
        private readonly ManualTimeProvider _clock = new();
        private readonly TaskCompletionSource _retryTimerRegistered =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Action? BeforeRetryTimerRegistration;
        internal Task RetryTimerRegistered => _retryTimerRegistered.Task;
        internal long EarliestTimerTimestamp => _clock.EarliestTimerTimestamp;
        internal void Advance(TimeSpan elapsed) => _clock.Advance(elapsed);
        public override long TimestampFrequency => _clock.TimestampFrequency;
        public override TimeZoneInfo LocalTimeZone => _clock.LocalTimeZone;
        public override DateTimeOffset GetUtcNow() => _clock.GetUtcNow();
        public override long GetTimestamp() => _clock.GetTimestamp();

        public override ITimer CreateTimer(
            TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var isRetryDelay = dueTime == TimeSpan.FromSeconds(1) && period == Timeout.InfiniteTimeSpan;
            if (isRetryDelay)
                Interlocked.Exchange(ref BeforeRetryTimerRegistration, null)?.Invoke();
            var timer = _clock.CreateTimer(callback, state, dueTime, period);
            if (isRetryDelay)
                _retryTimerRegistered.TrySetResult();
            return timer;
        }
    }

    private sealed class RecordingDelayPolicy(TimeSpan delay) : ISharpLinkRetryPolicy
    {
        private readonly TaskCompletionSource _evaluationStarted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _count;

        internal Task EvaluationStarted => _evaluationStarted.Task;
        internal int Count => Volatile.Read(ref _count);

        public SharpLinkRetryDecision Evaluate(in SharpLinkRetryContext context)
        {
            Interlocked.Increment(ref _count);
            _evaluationStarted.TrySetResult();
            return new SharpLinkRetryDecision(true, delay);
        }
    }

    private sealed class AlwaysRetryPolicy : ISharpLinkRetryPolicy
    {
        public SharpLinkRetryDecision Evaluate(in SharpLinkRetryContext context)
            => new(true, TimeSpan.Zero);
    }

    private sealed class ThrowingRetryPolicy : ISharpLinkRetryPolicy
    {
        public SharpLinkRetryDecision Evaluate(in SharpLinkRetryContext context)
            => throw new InvalidOperationException("injected runtime retry policy failure");
    }

    private static Exception CaptureException(Action action)
    {
        try
        {
            action();
            throw new Exception("expected exception");
        }
        catch (Exception exception)
        {
            return exception;
        }
    }
}
