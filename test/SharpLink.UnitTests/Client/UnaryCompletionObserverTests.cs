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

    private sealed class ResponseProbe : ISharpLinkResponseInterceptor
    {
        internal int Calls;
        public T OnResponse<T>(T response, SharpLinkUnaryCallContext context)
        {
            Calls++;
            return response;
        }
    }

    private readonly struct PublishedFailure(Exception error) : IUnaryCompletion<int>
    {
        public ValueTask<int> Complete(ValueTask<int> input, IUnaryRetryFailure? relay)
        {
            _ = input.GetAwaiter().GetResult();
            ThrowOriginal(error);
            return default;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowOriginal(Exception error) => throw error;

    private sealed class ThrowingResponse(Exception error) : ISharpLinkResponseInterceptor
    {
        public T OnResponse<T>(T response, SharpLinkUnaryCallContext context)
        {
            ThrowOriginal(error);
            return response;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowElsewhere(Exception error) => throw error;

    [Test]
    public async Task ReusedApplicationExceptionShouldKeepItsPublishedDispatchState()
    {
        await using var client = ClientBuilderTestHelper.Build(new TestClientTransportFactory());
        using var caller = new CancellationTokenSource();
        foreach (var error in new Exception[]
        {
            new InvalidOperationException("application failure"),
            new OperationCanceledException(caller.Token)
        })
        {
            // The response hook publishes the original throw. Reuse the same
            // exception on entry to the next observer, before it reads its input.
            var reused = false;
            var ambient = new AsyncLocal<string?>(change =>
            {
                if (reused || !change.ThreadContextChanged || change.CurrentValue != "observer")
                    return;
                try { ThrowElsewhere(error); }
                catch (Exception other) when (ReferenceEquals(other, error)) { reused = true; }
            });
            var trigger = new InlineSource<int>();
            var response = ClientResponseOnlyObserver<int>.Attach(
                new(new ThrowingResponse(error)), trigger.Task, default, ExecutionContext.Capture());
            ambient.Value = "observer";
            Interlocked.Increment(ref LogicalCalls(client));
            var result = UnaryCompletionObserver<int>.Observe(response, default, client);
            ambient.Value = null;
            trigger.SetResult(42);

            Ensure(reused && LogicalCalls(client) == 0, "the receiving context must run before public consumption");
            Ensure(error is OperationCanceledException ? result.IsCanceled : result.IsFaulted,
                "the application failure keeps its original public status");
            try
            {
                await result;
                throw new Exception("expected the application failure");
            }
            catch (Exception actual) when (ReferenceEquals(actual, error))
            {
                Ensure(actual.StackTrace is { } stack && stack.Contains(nameof(ThrowOriginal), StringComparison.Ordinal)
                    && !stack.Contains(nameof(ThrowElsewhere), StringComparison.Ordinal),
                    "a later throw of the same object must not replace the published stack");
            }
        }
    }

    [Test]
    public async Task ResponseReceiptsShouldPreserveCancellationStatusAndRejectStaleTokens()
    {
        using var caller = new CancellationTokenSource();
        var error = new OperationCanceledException(caller.Token);
        var inline = ClientResponseOnlyObserver<LeaseResult>.Failed(error);
        Ensure(inline.IsFaulted && !inline.IsCanceled, "inline hook cancellation is a fault");
        var task = inline.AsTask();
        Ensure(task.IsFaulted && ReferenceEquals(await EnsureThrows<OperationCanceledException>(task), error),
            "AsTask must preserve an inline hook fault");

        var trigger = new InlineSource<LeaseResult>();
        var pending = ClientResponseOnlyObserver<LeaseResult>.Attach(
            new(new ThrowingResponse(error)), trigger.Task, default, ExecutionContext.Capture());
        ExpectInvalid(() => pending.GetAwaiter().GetResult());
        trigger.SetResult(new(13));
        Ensure(pending.IsCanceled && !pending.IsFaulted, "pending hook cancellation is canceled");
        try
        {
            await pending;
            throw new Exception("expected hook cancellation");
        }
        catch (OperationCanceledException actual) when (ReferenceEquals(actual, error)) { }
        ExpectInvalid(() => pending.GetAwaiter().GetResult());
        ExpectInvalid(() => _ = pending.IsCompleted);

        var next = new InlineSource<LeaseResult>();
        var success = ClientResponseOnlyObserver<LeaseResult>.Attach(
            new(new ResponseProbe()), next.Task, default, ExecutionContext.Capture());
        next.SetResult(new(19));
        Ensure(success.IsCompletedSuccessfully && (await success).Value == 19, "a fresh lease must deliver its real response");

        static void ExpectInvalid(Action operation)
        {
            try { operation(); }
            catch (InvalidOperationException) { return; }
            throw new Exception("a pending or retired response receipt was accepted");
        }
    }

    [Test]
    public async Task InternalUnaryObserversShouldForwardFailureUntilPublicConsumption()
    {
        await using var client = ClientBuilderTestHelper.Build(new TestClientTransportFactory());
        using var caller = new CancellationTokenSource();
        var hook = new ResponseProbe();
        foreach (var error in new Exception[]
        {
            new SharpLinkException(SharpLinkErrorCode.Unavailable, 7, "peer unavailable"),
            new OperationCanceledException(caller.Token)
        })
        {
            var trigger = new InlineSource<int>();
            var first = UnaryCompletionSource<int, PublishedFailure>.Attach(
                trigger.Task, new(error), logicalOwner: null);
            // Snapshot the first throw on entry to the receiving context,
            // before any internal observer can consume the published failure.
            string? originalStack = null;
            var terminal = new AsyncLocal<bool>(change =>
            {
                if (change.ThreadContextChanged && change.CurrentValue)
                    originalStack ??= error.StackTrace;
            });
            terminal.Value = true;
            var terminalContext = ExecutionContext.Capture();
            terminal.Value = false;
            var physical = ClientResponseOnlyObserver<int>.Attach(
                new(hook), first, default, terminalContext);
            var direct = UnaryInterceptorDeadlineRace.Rent(physical, default).StartDirectAsync(null, caller.Token);
            Interlocked.Increment(ref LogicalCalls(client));
            var result = UnaryCompletionObserver<int>.Observe(direct, default, client);
            trigger.SetResult(0);

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (!result.IsCompleted)
                await Task.Delay(1, timeout.Token);
            Ensure(hook.Calls == 0 && LogicalCalls(client) == 0, "faults skip transforms and release before consumption");
            Ensure(error is OperationCanceledException ? result.IsCanceled : result.IsFaulted,
                "the public result must preserve fault and cancellation status");
            Ensure(originalStack is not null && originalStack == error.StackTrace,
                "internal consumers must not rethrow an observed failure");
            try
            {
                await result;
                throw new Exception("expected the original failure");
            }
            catch (Exception actual) when (ReferenceEquals(actual, error))
            {
                Ensure(actual.StackTrace?.Contains(nameof(ThrowOriginal), StringComparison.Ordinal) == true,
                    "public consumption must retain the first throw site");
            }
        }
    }

    [Test]
    public async Task ForwardedCancellationShouldCancelThePublicTask()
    {
        using var caller = new CancellationTokenSource();
        var trigger = new InlineSource<int>();
        var first = UnaryCompletionSource<int, PublishedFailure>.Attach(
            trigger.Task, new(new OperationCanceledException(caller.Token)), logicalOwner: null);
        var observed = UnaryCompletionSource<int, UnaryCompletionObserver<int>>.Attach(
            first, default, logicalOwner: null).AsTask();
        trigger.SetResult(1);
        await EnsureThrows<OperationCanceledException>(observed.WaitAsync(TimeSpan.FromSeconds(5)));
        Ensure(observed.IsCanceled && !observed.IsFaulted, "forwarding must preserve cancellation through AsTask");
    }

    [Test]
    public async Task FailurePublishedBeforeRegistrationShouldStillReachTheMatchingObserver()
    {
        var error = new InvalidOperationException("already published");
        try { ThrowOriginal(error); }
        catch (Exception original) when (ReferenceEquals(original, error)) { }
        var originalStack = error.StackTrace;
        var first = ClientResponseOnlyObserver<int>.Failed(error);
        // Drive the race after the initial pending check but before registration.
        var observed = UnaryCompletionSource<int, UnaryCompletionObserver<int>>.Attach(
            first, default, logicalOwner: null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!observed.IsCompleted)
            await Task.Delay(1, timeout.Token);
        Ensure(observed.IsFaulted && error.StackTrace == originalStack,
            "late registration must consume the original dispatch state without throwing");
        Ensure(ReferenceEquals(await EnsureThrows<InvalidOperationException>(observed.AsTask()), error),
            "the public task must throw the original failure");
    }

    // A wrapper may register the very same callback on a framework source.
    // It still owns its GetResult and may throw a different exception.
    private sealed class ForwardingSource(ValueTask<int> inner, Exception? innerError, Exception error,
        Action? onRegister) : IValueTaskSource<int>
    {
        internal int Consumptions;
        public ValueTaskSourceStatus GetStatus(short token) =>
            inner.IsCompleted ? ValueTaskSourceStatus.Faulted : ValueTaskSourceStatus.Pending;

        public int GetResult(short token)
        {
            Consumptions++;
            try { _ = inner.GetAwaiter().GetResult(); }
            catch (Exception caught) when (ReferenceEquals(caught, innerError)) { }
            ThrowOriginal(error);
            return 0;
        }

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            onRegister?.Invoke();
            inner.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(
                state is Action action ? action : () => continuation(state));
        }
    }

    [Test]
    public async Task ForwardedRegistrationShouldNeverBypassUserGetResult()
    {
        await using var client = ClientBuilderTestHelper.Build(new TestClientTransportFactory());
        foreach (var timing in new[] { "inline", "registering", "pending" })
            foreach (var innerError in new[] { null, new InvalidOperationException("inner") })
            {
                var error = new InvalidOperationException(timing);
                var trigger = new InlineSource<int>();
                var inner = innerError is null
                    ? UnaryCompletionSource<int, UnaryCompletionObserver<int>>.Attach(trigger.Task, default, logicalOwner: null)
                    : UnaryCompletionSource<int, PublishedFailure>.Attach(trigger.Task, new(innerError), logicalOwner: null);
                var wrapper = new ForwardingSource(inner, innerError, error,
                    timing == "registering" ? () => trigger.SetResult(1) : null);
                if (timing == "inline")
                    trigger.SetResult(1);
                Interlocked.Increment(ref LogicalCalls(client));
                var result = UnaryCompletionObserver<int>.Observe(new(wrapper, 0), default, client);
                if (timing == "pending")
                    trigger.SetResult(1);
                try
                {
                    await result.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
                    throw new Exception("expected wrapper failure");
                }
                catch (InvalidOperationException actual) when (ReferenceEquals(actual, error))
                {
                    Ensure(wrapper.Consumptions == 1 && LogicalCalls(client) == 0,
                        "the registered wrapper consumes its own result exactly once");
                }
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

    private sealed class FailureProbe(ValueTask<int> result) : IUnaryInputObserver<int>
    {
        private UnaryFailureInput<int> _input;
        internal readonly TaskCompletionSource<Exception> Received = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void BindFailure(Action callback, IUnaryResultSource<int> source, short token)
            => _input.Bind(result, source, token);

        internal void Finish()
        {
            try
            {
                if (!_input.IsBound)
                {
                    _ = result.GetAwaiter().GetResult();
                    throw new InvalidOperationException("Expected the original remote failure.");
                }
                Received.SetResult(_input.Consume().SourceException);
            }
            catch (Exception error) { Received.SetException(error); }
        }
    }

    [Test]
    [Arguments(2)]
    [Arguments(3)]
    public async Task TerminalWireErrorShouldReachTheObserverBeforeItsFirstThrow(int attempts)
    {
        var transport = new TestClientTransportFactory();
        await using var client = ClientBuilderTestHelper.Build(transport,
            builder => ConfigureRetry(builder, RetryOptions(attempts, TimeSpan.Zero)));
        await client.ConnectAsync();
        var site = await ClientInvokerTestHelper.PrepareAsync(client, transport);
        var result = InvokeRetry(client, site, RetryPath.FirstAttempt, SharpLinkTelemetryDetailMode.Basic);
        var probe = new FailureProbe(result);
        result.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(probe.Finish);
        for (var i = 1; i <= attempts; i++)
        {
            var request = await transport.Connection.WaitForSentPacket(ProtocolV2FrameType.Request)
                .WaitAsync(TimeSpan.FromSeconds(5));
            var payload = new ArrayBufferWriter<byte>();
            ProtocolV2PayloadCodec.WriteError(payload, SharpLinkErrorCode.Unavailable, (ushort)i, $"peer {i}", 128, out _);
            await transport.Connection.InjectFrameAsync(ProtocolV2FrameType.Response,
                ProtocolV2FrameFlags.Error, request.RequestId, payload.WrittenMemory);
        }
        var failure = await probe.Received.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Ensure(failure is SharpLinkException { Code: SharpLinkErrorCode.Unavailable, StackTrace: null } remote &&
            remote.DetailCode == attempts && remote.Message == $"peer {attempts}" && LogicalCalls(client) == 0,
            "only the last error reaches the logical owner, without an internal throw");

        var next = InvokeRetry(client, site, RetryPath.FirstAttempt, SharpLinkTelemetryDetailMode.Basic);
        var first = await transport.Connection.WaitForSentPacket(ProtocolV2FrameType.Request).WaitAsync(TimeSpan.FromSeconds(5));
        await InjectErrorAsync(transport, first, SharpLinkErrorCode.Unavailable);
        var second = await transport.Connection.WaitForSentPacket(ProtocolV2FrameType.Request).WaitAsync(TimeSpan.FromSeconds(5));
        await transport.Connection.InjectInt32ResponseAsync(unchecked((long)second.RequestId), 35);
        Ensure(await next.AsTask().WaitAsync(TimeSpan.FromSeconds(5)) == 35 && LogicalCalls(client) == 0,
            "a later successful retry cannot inherit the previous terminal error");
    }

    [Test]
    public async Task ExhaustedRetryCannotLeaveARelayOnTheNextDirectLoop()
    {
        var transport = new TestClientTransportFactory();
        await using var client = ClientBuilderTestHelper.Build(transport,
            builder => ConfigureRetry(builder, RetryOptions(2, TimeSpan.Zero)));
        await client.ConnectAsync();
        var site = await ClientInvokerTestHelper.PrepareAsync(client, transport);
        Ensure(client.GetVersionConnections()[0].TryGetConnection(out var connection), "prepared connection");
        var table = connection.PendingCalls;
        object? owner = null;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        foreach (var path in new[] { RetryPath.FirstAttempt, RetryPath.Direct })
        {
            var result = InvokeRetry(client, site, path, SharpLinkTelemetryDetailMode.Basic);
            for (var attempt = 1; attempt <= 2; ++attempt)
            {
                var request = await transport.Connection.WaitForSentPacket(ProtocolV2FrameType.Request)
                    .WaitAsync(timeout.Token);
                var call = PendingRequestTableTestFixture.CaptureSinglePendingCall(table);
                var current = call.GetType().GetProperty("CompletionObserver")!.GetValue(call);
                owner ??= current;
                Ensure(current is not null && ReferenceEquals(owner, current),
                    "both loops must acquire the same physical attempt observer");
                var payload = new ArrayBufferWriter<byte>();
                ProtocolV2PayloadCodec.WriteError(payload, SharpLinkErrorCode.Unavailable, (ushort)attempt,
                    $"{path} {attempt}", 128, out _);
                await transport.Connection.InjectFrameAsync(ProtocolV2FrameType.Response,
                    ProtocolV2FrameFlags.Error, request.RequestId, payload.WrittenMemory);
            }
            while (!result.IsCompleted || table.ActiveCount != 0)
                await Task.Delay(1, timeout.Token);
            Ensure(result.IsFaulted && LogicalCalls(client) == 0,
                "a terminal failure cannot be mistaken for a default response");
            try
            {
                _ = await result;
                throw new Exception("expected the last error");
            }
            catch (SharpLinkException error)
            {
                Ensure(error.Code == SharpLinkErrorCode.Unavailable && error.DetailCode == 2 &&
                    error.Message == $"{path} 2", "each logical call must throw its own terminal failure");
            }
        }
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
