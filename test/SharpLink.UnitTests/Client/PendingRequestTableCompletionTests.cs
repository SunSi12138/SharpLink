using System.Buffers.Binary;
using System.IO.Pipelines;
using System.Reflection;
using SharpLink.Client;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.UnitTests.Client;

public sealed partial class PendingRequestTableCompletionTests
{
    [Test]
    public async Task PublishedUnaryCancellationShouldSendCancelWhenPostThrowsAfterConsumption()
    {
        await using var client = ClientBuilderTestHelper.Build(new TestClientTransportFactory());
        var context = (SharpLinkRuntimeContext)client.RuntimeContext;
        var input = new Pipe();
        var output = new Pipe();
        await using var session = RpcSessionTestFixture.CreateSessionOverTestTransport("pending-post",
            input.Reader, output.Writer, RpcSessionTestFixture.ClientOptions(context), completeHandshake: false);
        RpcSessionTestFixture.CompleteHandshake(session, ProtocolV2Capabilities.CancellationReason);
        using var lifetime = new CancellationTokenSource();
        await using var connection = new ClientConnection(client, session, lifetime, 1, context);
        var table = connection.PendingCalls;
        using var cancellation = new CancellationTokenSource();
        var operation = table.Rent(Int32Codec.Instance, PendingCallKind.Unary, default, cancellation.Token, out var id);
        var writer = session.RentFrameWriter();
        using (writer.BeginPacketScope(ProtocolV2FrameType.Request,
            ProtocolV2FrameFlags.HasReturn | ProtocolV2FrameFlags.Cancellable, (ulong)id))
        {
            var prefix = writer.GetSpan(ProtocolV2Constants.RequestPrefixBytes);
            BinaryPrimitives.WriteInt64LittleEndian(prefix, 1);
            BinaryPrimitives.WriteInt64LittleEndian(prefix[8..], 1);
            writer.Advance(ProtocolV2Constants.RequestPrefixBytes);
        }
        var frame = session.PrepareOutboundFrame(writer, default);
        if (!table.TryPublishRequest(id, session, frame, false, default, table, out _, out var rejection))
        {
            if (rejection is null)
                context.Buffers.Return(frame);
            throw new InvalidOperationException("The request was not published.", rejection);
        }

        var consumer = new ThrowAfterPostContext(operation);
        try
        {
            cancellation.Cancel(throwOnFirstException: true);
            throw new InvalidOperationException("Lost the original Post failure.");
        }
        catch (Exception error) when (ReferenceEquals(error, consumer.Failure)) { }

        if (consumer.Calls != 1 || consumer.Error is not OperationCanceledException cancelled ||
            cancelled.CancellationToken != cancellation.Token || table.Count != 0 || connection.ActiveCallCount != 0)
            throw new InvalidOperationException("The caller and the pending slot must each finish once.");

        // The Request is always present. Inspect the flushed bytes without waiting for a missing Cancel.
        await session.FlushSendQueueAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        if (!output.Reader.TryRead(out var read))
            throw new InvalidOperationException("The published Request was not flushed.");
        var remaining = read.Buffer;
        var valid = ProtocolV2FrameParser.TryReadFrame(ref remaining, context.Protocol, out var request, out _) &&
            request.Type == ProtocolV2FrameType.Request && request.RequestId == (ulong)id &&
            ProtocolV2FrameParser.TryReadFrame(ref remaining, context.Protocol, out var cancel, out var payload) &&
            cancel.Type == ProtocolV2FrameType.Cancel && cancel.RequestId == (ulong)id &&
            ProtocolV2PayloadCodec.ReadCancelReason(payload) == ProtocolV2CancelReason.UserCancellation &&
            remaining.IsEmpty;
        output.Reader.AdvanceTo(read.Buffer.End);
        await input.Writer.CompleteAsync();
        await output.Reader.CompleteAsync();
        if (!valid)
            throw new InvalidOperationException("Expected one published Request followed by its user Cancel.");
    }

    [Test]
    public async Task WireRejectionsShouldKeepSeparateErrorsAndPreserveObservedDispatchState()
    {
        var clock = new ManualTimeProvider();
        await using var client = ClientBuilderTestHelper.Build(
            new TestClientTransportFactory(), builder => builder.UseTimeProvider(clock));
        var context = (SharpLinkRuntimeContext)client.RuntimeContext;
        var input = new Pipe();
        var output = new Pipe();
        await using var session = RpcSessionTestFixture.CreateSessionOverTestTransport("wire-rejection",
            input.Reader, output.Writer, RpcSessionTestFixture.ClientOptions(context), completeHandshake: false);
        RpcSessionTestFixture.CompleteHandshake(session, ProtocolV2Capabilities.CancellationReason);
        using var lifetime = new CancellationTokenSource();
        await using var connection = new ClientConnection(client, session, lifetime, 1, context);
        var table = connection.PendingCalls;
        var error = new ProtocolV2Error(SharpLinkErrorCode.ResourceExhausted,
            SharpLinkErrorDetails.ResourceExhausted.AdmissionQueue,
            "Server admission rejected the call (admission_queue; queue/queue_count).", false);

        var stagedError = typeof(RpcRequestOperation<int>).GetField("_wireError",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var first = Reject();
        first.Data.Add("private", 1);
        var second = Reject();
        if (ReferenceEquals(first, second) || second.Data.Contains("private"))
            throw new InvalidOperationException("A queue rejection leaked a previous caller's exception.");

        await VerifyTaskBridgeAsync(convertBeforeDispatch: true);
        await VerifyTaskBridgeAsync(convertBeforeDispatch: false);

        var observer = new ThrowingWireObserver();
        var observed = Reject(observer);
        if (!ReferenceEquals(observed, observer.Observed) ||
            observed.StackTrace?.Contains(nameof(ThrowingWireObserver), StringComparison.Ordinal) != true)
            throw new InvalidOperationException("An observer's original dispatch state was lost.");

        var local = table.Rent(Int32Codec.Instance, out var localId);
        if (!table.DispatchError(localId, observed) || stagedError.GetValue(local) is not null)
            throw new InvalidOperationException("A previously thrown error used the fresh wire path.");
        try
        {
            _ = await local.AsValueTask();
            throw new InvalidOperationException("The existing exception was lost.");
        }
        catch (SharpLinkException failure) when (ReferenceEquals(failure, observed)) { }

        var expired = table.Rent(Int32Codec.Instance, PendingCallKind.Unary,
            RpcDeadline.Create(TimeSpan.FromSeconds(1), clock), default, out var expiredId);
        clock.AdvanceWithoutRunningTimers(TimeSpan.FromSeconds(1));
        if (!table.DispatchWireError(expiredId, in error) || stagedError.GetValue(expired) is not null)
            throw new InvalidOperationException("The wire error displaced the deadline.");
        ExpectDeadline(expired);

        var reentrant = table.Rent(Int32Codec.Instance, out var requestId);
        var consumer = new ThrowAfterPostContext(reentrant);
        try
        {
            table.DispatchWireError(requestId, in error);
            throw new InvalidOperationException("The reentrant Post failure was lost.");
        }
        catch (Exception failure) when (ReferenceEquals(failure, consumer.Failure)) { }
        if (consumer.Calls != 1 || consumer.Error is not SharpLinkException remote ||
            remote.DetailCode != error.DetailCode || remote.Message != error.Message ||
            table.Count != 0 || connection.ActiveCallCount != 0)
            throw new InvalidOperationException("A failing Post lost the rejection or stranded its slot.");
        await input.Writer.CompleteAsync();
        await output.Reader.CompleteAsync();

        async Task VerifyTaskBridgeAsync(bool convertBeforeDispatch)
        {
            var operation = table.Rent(Int32Codec.Instance, out var id);
            var receipt = operation.AsValueTask();
            var task = convertBeforeDispatch ? receipt.AsTask() : null;
            if (task?.IsCompleted == true)
                throw new InvalidOperationException("The task bridge completed before dispatch.");

            // Inspect the error while publication still owns the rental. AsTask
            // may consume it and recycle the operation before Dispatch returns.
            object? staged = null;
            operation.BeforeCompleteFinishForTests = () =>
            {
                operation.BeforeCompleteFinishForTests = null;
                staged = stagedError.GetValue(operation);
            };
            if (!table.DispatchWireError(id, in error) || staged is not SharpLinkException expected)
                throw new InvalidOperationException("The task bridge lost the private wire error.");
            task ??= receipt.AsTask();
            try
            {
                _ = await task.WaitAsync(TimeSpan.FromSeconds(5));
                throw new InvalidOperationException("The wire rejection must fault the task.");
            }
            catch (SharpLinkException failure) when (ReferenceEquals(failure, expected)) { }
            if (!task.IsFaulted || !ReferenceEquals(task.Exception?.InnerException, expected) ||
                table.Count != 0 || connection.ActiveCallCount != 0)
                throw new InvalidOperationException("AsTask changed the exception or retained the call.");
        }

        SharpLinkException Reject(IPendingCallCompletionObserver? observer = null)
        {
            var operation = table.Rent(Int32Codec.Instance, PendingCallKind.Unary, default, default, out var id, observer);
            var receipt = operation.AsValueTask();
            if (!table.DispatchWireError(id, in error) || !receipt.IsFaulted || receipt.IsCompletedSuccessfully ||
                table.DispatchWireError(id, in error) || connection.ActiveCallCount != 0)
                throw new InvalidOperationException("The rejected Unary did not finish exactly once.");
            var staged = stagedError.GetValue(operation);
            if ((staged is null) != (observer is not null))
                throw new InvalidOperationException("Only private errors should bypass dispatch capture.");
            try { _ = receipt.GetAwaiter().GetResult(); }
            catch (SharpLinkException failure) when (failure.Code == error.Code &&
                failure.DetailCode == error.DetailCode && failure.Message == error.Message)
            {
                if (staged is not null && !ReferenceEquals(failure, staged))
                    throw new InvalidOperationException("The caller did not receive the staged exception.");
                return failure;
            }
            throw new InvalidOperationException("The rejected Unary succeeded.");
        }
    }

    private sealed class ThrowingWireObserver : IPendingCallCompletionObserver
    {
        internal Exception? Observed;
        public void OnResponseObserved() => throw new InvalidOperationException("Unexpected response.");
        public void OnPendingCallCompleted(in PendingCallCompletion completion)
        {
            try { throw completion.Exception!; }
            catch (SharpLinkException error) { Observed = error; }
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public void ResponseShouldFinishEveryOwnerDespiteCallbackFailures(bool wireRetry)
    {
        var owner = new FailingOwner();
        using var table = PendingRequestTableTestFixture.Create(1, owner);
        var operation = table.Rent(Int32Codec.Instance, PendingCallKind.Unary, default, default, out var id, owner);
        var consumer = new ThrowAfterPostContext(operation);
        try
        {
            if (wireRetry)
            {
                var writer = new ArrayBufferWriter<byte>();
                ProtocolV2PayloadCodec.WriteError(writer, SharpLinkErrorCode.Unavailable, 0, "retry", 128, out _);
                table.DispatchWireUnavailable(id, new ReadOnlySequence<byte>(writer.WrittenMemory), default, 128);
            }
            else
            {
                var payload = new ReadOnlySequence<byte>(BitConverter.GetBytes(42));
                table.Dispatch(id, ref payload);
            }
            throw new InvalidOperationException("Lost terminal callback failures.");
        }
        catch (AggregateException errors)
        {
            if (errors.InnerExceptions is not [var observer, var post, var completion, var release, var idle] ||
                observer != owner.ObserverFailure || post != consumer.Failure || completion != owner.OwnerFailure ||
                release != owner.ReleaseFailure || idle != owner.IdleFailure)
                throw new InvalidOperationException("Expected every original failure in completion order.", errors);
        }
        if (consumer.Calls != 1 || consumer.Error is not null || consumer.Result != (wireRetry ? 0 : 42) ||
            owner.Retries != (wireRetry ? 1 : 0) || owner.References != 0 || table.ActiveCount != 0 || table.Count != 0)
            throw new InvalidOperationException("Failed callbacks lost a result or stranded an owner.");
    }

    [Test]
    public void DeadlineScanShouldReportThrowingPostAndRearmLaterRequests()
    {
        var clock = new ManualTimeProvider();
        var owner = new RecordingOwner();
        using var table = PendingRequestTableTestFixture.Create(4, owner, timeProvider: clock);
        var now = RpcDeadline.Create(TimeSpan.FromSeconds(1), clock);
        var later = RpcDeadline.Create(TimeSpan.FromSeconds(3), clock);
        var first = table.Rent(Int32Codec.Instance, PendingCallKind.Unary, now, default, out _);
        var consumer = new ThrowAfterPostContext(first);
        var second = table.Rent(Int32Codec.Instance, PendingCallKind.Unary, now, default, out _);
        var third = table.Rent(Int32Codec.Instance, PendingCallKind.Unary, later, default, out _);

        // Only this thread drives the timer. A failing Post must not escape a real timer callback.
        clock.Advance(TimeSpan.FromSeconds(1));
        if (consumer.Calls != 1 || consumer.Error is not SharpLinkException { Code: SharpLinkErrorCode.DeadlineExceeded } ||
            owner.Failures is not [var failure] || failure != consumer.Failure || owner.Completed != 2 ||
            table.ActiveCount != 1 || third.AsValueTask().IsCompleted || !clock.HasActiveTimerAt(later.Timestamp))
            throw new InvalidOperationException("A throwing notification interrupted the remaining deadline scan.");
        ExpectDeadline(second);
        clock.Advance(TimeSpan.FromSeconds(2));
        ExpectDeadline(third);
        if (owner.Completed != 3 || table.ActiveCount != 0 || table.Count != 0)
            throw new InvalidOperationException("The later request lost its deadline.");
    }

    [Test]
    [Arguments("sample")]
    [Arguments("change")]
    [Arguments("repeat")]
    [Arguments("compare")]
    [Arguments("replace")]
    public void FailedDeadlineRegistrationShouldReleaseCapacityAndPreserveWakeups(string failure)
    {
        var clock = new FailingClock();
        var owner = new RecordingOwner();
        var overlap = failure is "compare" or "replace";
        using var table = PendingRequestTableTestFixture.Create(overlap ? 2 : 1, owner, timeProvider: clock);
        var first = RpcDeadline.Create(TimeSpan.FromSeconds(1), clock);
        var next = RpcDeadline.Create(TimeSpan.FromSeconds(2), clock);
        var last = RpcDeadline.Create(TimeSpan.FromSeconds(3), clock);
        var survivor = overlap ? table.Rent(Int32Codec.Instance, PendingCallKind.Unary, last, default, out _) : null;
        if (failure is "sample" or "compare")
            clock.FailOnSample = 1;
        else
            clock.OnChange = () =>
            {
                if (failure == "repeat")
                    clock.OnChange = () => throw new InvalidOperationException("Repair failed.");
                throw clock.Failure;
            };

        try
        {
            if (overlap)
                table.RegisterStream(PendingCallKind.DuplexStreaming, new Sink(), first, default, owner);
            else
                table.Rent(Int32Codec.Instance, PendingCallKind.ClientStreaming, first, default, out _, owner);
            throw new InvalidOperationException("Expected the original scheduling failure.");
        }
        catch (Exception error) when (ReferenceEquals(error, clock.Failure)) { }

        var live = overlap ? 1 : 0;
        if (table.ActiveCount != live || table.Count != live || owner.Completed != 1 ||
            owner.Observed != 1 || owner.References != 0)
            throw new InvalidOperationException("Failed registration leaked a slot or its completion observer.");

        var replacement = table.Rent(Int32Codec.Instance, PendingCallKind.Unary, next, default, out _);
        clock.TimerClock.Advance(TimeSpan.FromSeconds(2));
        ExpectDeadline(replacement);
        if (survivor is not null)
        {
            if (survivor.AsValueTask().IsCompleted || !clock.TimerClock.HasActiveTimerAt(last.Timestamp))
                throw new InvalidOperationException("An existing timer was lost during failed registration.");
            clock.TimerClock.Advance(TimeSpan.FromSeconds(1));
            ExpectDeadline(survivor);
        }
        if (owner.Completed != live + 2 || table.ActiveCount != 0 || table.Count != 0)
            throw new InvalidOperationException("Subsequent registrations did not drain exactly once.");
    }

    [Test]
    public void FailedArmShouldPreserveAReentrantReplacementAndTheOriginalFailure()
    {
        var clock = new FailingClock();
        using var table = PendingRequestTableTestFixture.Create(1, timeProvider: clock);
        using var cancellation = new CancellationTokenSource();
        var first = RpcDeadline.Create(TimeSpan.FromSeconds(1), clock);
        var later = RpcDeadline.Create(TimeSpan.FromSeconds(2), clock);
        RpcRequestOperation<int>? replacement = null;
        clock.OnChange = () =>
        {
            cancellation.Cancel();
            replacement = table.Rent(Int32Codec.Instance, PendingCallKind.Unary, later, default, out _);
            throw clock.Failure;
        };
        try
        {
            table.Rent(Int32Codec.Instance, PendingCallKind.Unary, first, cancellation.Token, out _);
            throw new InvalidOperationException("Expected the timer failure.");
        }
        catch (Exception error) when (ReferenceEquals(error, clock.Failure)) { }

        if (replacement is null || !table.Contains(replacement.Id) || table.ActiveCount != 1)
            throw new InvalidOperationException("Failed registration removed a replacement.");
        clock.TimerClock.Advance(TimeSpan.FromSeconds(2));
        ExpectDeadline(replacement);
    }

    [Test]
    public void ClockReentryDuringComparisonMustNotOverwriteAnEarlierDeadline()
    {
        var clock = new FailingClock();
        using var table = PendingRequestTableTestFixture.Create(4, timeProvider: clock);
        var first = RpcDeadline.Create(TimeSpan.FromSeconds(1), clock);
        var middle = RpcDeadline.Create(TimeSpan.FromSeconds(2), clock);
        var last = RpcDeadline.Create(TimeSpan.FromSeconds(3), clock);
        var existing = table.Rent(Int32Codec.Instance, PendingCallKind.Unary, last, default, out _);
        RpcRequestOperation<int>? nested = null;
        clock.OnSample = () => nested = table.Rent(Int32Codec.Instance, PendingCallKind.Unary, first, default, out _);
        var outer = table.Rent(Int32Codec.Instance, PendingCallKind.Unary, middle, default, out _);
        if (nested is null || !clock.TimerClock.HasActiveTimerAt(first.Timestamp))
            throw new InvalidOperationException("The outer comparison lost a reentrant registration.");
        clock.TimerClock.Advance(TimeSpan.FromSeconds(1));
        ExpectDeadline(nested);
        clock.TimerClock.Advance(TimeSpan.FromSeconds(1));
        ExpectDeadline(outer);
        clock.TimerClock.Advance(TimeSpan.FromSeconds(1));
        ExpectDeadline(existing);
    }

    [Test]
    public void FailedRegistrationShouldPreserveSchedulingErrorWhenCleanupThrows()
    {
        var clock = new FailingClock();
        var owner = new FailingOwner();
        using var table = PendingRequestTableTestFixture.Create(1, owner, timeProvider: clock);
        var deadline = RpcDeadline.Create(TimeSpan.FromSeconds(1), clock);
        clock.FailOnSample = 1;
        try
        {
            table.Rent(Int32Codec.Instance, PendingCallKind.Unary, deadline, default, out _, owner);
            throw new InvalidOperationException("Expected the clock failure.");
        }
        catch (Exception error) when (ReferenceEquals(error, clock.Failure)) { }

        if (owner.References != 0 || table.Count != 0 || table.ActiveCount != 0)
            throw new InvalidOperationException("Cleanup failures stranded a registration.");
    }

    [Test]
    [Arguments("refuse")]
    [Arguments("repeat")]
    [Arguments("earlier")]
    [Arguments("scan")]
    public void FailedFinalArmShouldRepairTheLatestDeadlineAndKeepTheFirstFailure(string scenario)
    {
        var clock = new FailingClock();
        using var table = PendingRequestTableTestFixture.Create(4, timeProvider: clock);
        var first = RpcDeadline.Create(TimeSpan.FromSeconds(1), clock);
        var earlier = RpcDeadline.Create(TimeSpan.FromSeconds(2), clock);
        var later = RpcDeadline.Create(TimeSpan.FromSeconds(3), clock);
        var last = RpcDeadline.Create(TimeSpan.FromSeconds(4), clock);
        var trigger = table.Rent(Int32Codec.Instance, PendingCallKind.Unary, first, default, out _);
        var survivor = table.Rent(Int32Codec.Instance, PendingCallKind.Unary, later, default, out _);
        RpcRequestOperation<int>? nested = null;
        var armFailure = new InvalidOperationException("Final timer change failed.");
        if (scenario == "scan")
            clock.FailOnSample = 3; // After the trigger's hint and claim, fail the survivor's hint.

        // Allow the scanner's first arm. Its final Change can invalidate a successful
        // earlier arm, including one installed by a registration inside Change itself.
        var repairs = 0;
        clock.OnChange = () => clock.OverrideChange = inner =>
        {
            if (scenario == "earlier")
                nested = table.Rent(Int32Codec.Instance, PendingCallKind.Unary, earlier, default, out _);
            inner.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            clock.OnChange = () =>
            {
                repairs++;
                if (scenario == "repeat")
                    throw new InvalidOperationException("Repair failed.");
            };
            if (scenario == "refuse")
                return false;
            throw armFailure;
        };

        Exception? observed = null;
        try { clock.TimerClock.Advance(TimeSpan.FromSeconds(1)); }
        catch (Exception error) { observed = error; }
        if (scenario == "refuse" ? observed is not InvalidOperationException :
            !ReferenceEquals(observed, scenario == "scan" ? clock.Failure : armFailure))
            throw new InvalidOperationException("The first scheduler failure was lost.", observed);
        ExpectDeadline(trigger);
        if (repairs != 1 || (nested is not null) != (scenario == "earlier") ||
            (scenario == "repeat" ? clock.TimerClock.EarliestTimerTimestamp != long.MaxValue :
                !clock.TimerClock.HasActiveTimerAt(nested is null ? later.Timestamp : earlier.Timestamp)))
            throw new InvalidOperationException("The final arm did not retry the current revision exactly once.");

        var followUp = table.Rent(Int32Codec.Instance, PendingCallKind.Unary, last, default, out _);
        clock.TimerClock.Advance(TimeSpan.FromSeconds(1));
        if (nested is not null)
            ExpectDeadline(nested);
        clock.TimerClock.Advance(TimeSpan.FromSeconds(1));
        ExpectDeadline(survivor);
        clock.TimerClock.Advance(TimeSpan.FromSeconds(1));
        ExpectDeadline(followUp);
    }

    [Test]
    public void SuccessfulChangeMustRecheckAnOverlappingFailureForTheSameHint()
    {
        var clock = new FailingClock();
        using var table = PendingRequestTableTestFixture.Create(2, timeProvider: clock);
        var first = RpcDeadline.Create(TimeSpan.FromSeconds(1), clock);
        var later = RpcDeadline.Create(TimeSpan.FromSeconds(2), clock);
        FailRegistration(first);

        // Reuse the failed hint. Before this successful Change returns, a nested
        // attempt to repair that same hint disables the timer and fails twice.
        clock.OverrideChange = inner =>
        {
            var changed = inner.Change(TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);
            FailRegistration(later);
            return changed;
        };
        var survivor = table.Rent(Int32Codec.Instance, PendingCallKind.Unary, later, default, out _);
        clock.TimerClock.Advance(TimeSpan.FromSeconds(2));
        ExpectDeadline(survivor);

        void FailRegistration(RpcDeadline deadline)
        {
            clock.OverrideChange = inner =>
            {
                inner.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                clock.OnChange = () => throw clock.Failure;
                throw clock.Failure;
            };
            try
            {
                table.Rent(Int32Codec.Instance, PendingCallKind.Unary, deadline, default, out _);
                throw new InvalidOperationException("Expected both timer changes to fail.");
            }
            catch (Exception error) when (ReferenceEquals(error, clock.Failure)) { }
        }
    }

    [Test]
    public void FinalArmShouldSkipTheTimerDisposedDuringItsClockSample()
    {
        var clock = new FailingClock();
        using var table = PendingRequestTableTestFixture.Create(2, timeProvider: clock);
        var first = RpcDeadline.Create(TimeSpan.FromSeconds(1), clock);
        var later = RpcDeadline.Create(TimeSpan.FromSeconds(3), clock);
        var trigger = table.Rent(Int32Codec.Instance, PendingCallKind.Unary, first, default, out _);
        var survivor = table.Rent(Int32Codec.Instance, PendingCallKind.Unary, later, default, out _);
        clock.OnChange = () => clock.OnSample = () =>
        {
            table.Dispose();
            clock.OnChange = () => throw new InvalidOperationException("Changed a disposed timer.");
        };

        clock.TimerClock.Advance(TimeSpan.FromSeconds(1));
        ExpectDeadline(trigger);
        if (!survivor.AsValueTask().IsCompleted || table.ActiveCount != 0 || clock.TimerClock.ActiveTimerCount != 0)
            throw new InvalidOperationException("Disposal did not drain the survivor.");
        try { _ = survivor.AsValueTask().GetAwaiter().GetResult(); }
        catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.ConnectionClosed) { return; }
        throw new InvalidOperationException("The survivor did not observe disposal.");
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public void FailedTimerDisableShouldStillDisposeOnceAndPreserveTheFirstError(
        bool alreadyDisposed, bool failDispose)
    {
        var clock = new FailingClock();
        using var scheduler = new PendingDeadlineScheduler(clock, static () => { });
        scheduler.Observe(RpcDeadline.Create(TimeSpan.FromMinutes(1), clock));
        var disableError = alreadyDisposed ? new ObjectDisposedException("timer") : clock.Failure;
        var disposeError = new InvalidOperationException("Timer disposal failed.");
        var disposeCalls = 0;
        clock.OnChange = () =>
        {
            scheduler.Dispose();
            throw disableError;
        };
        clock.OnDispose = () =>
        {
            disposeCalls++;
            if (failDispose)
                throw disposeError;
        };

        Exception? observed = null;
        try { scheduler.Dispose(); }
        catch (Exception failure) { observed = failure; }
        scheduler.Dispose();

        var expected = alreadyDisposed ? (failDispose ? disposeError : null) : disableError;
        if (!ReferenceEquals(observed, expected))
            throw new InvalidOperationException("Unexpected timer shutdown error.", observed);
        if (disposeCalls != 1 || clock.TimerClock.ActiveTimerCount != 0)
            throw new InvalidOperationException("A failed disable must still release the timer exactly once.");
    }

    [Test]
    public void FailedClockDuringPostRegistrationDisposalShouldDrainTheLateSlot()
    {
        var clock = new FailingClock();
        var owner = new RecordingOwner();
        using var table = PendingRequestTableTestFixture.Create(1, owner, timeProvider: clock);
        var deadline = RpcDeadline.Create(TimeSpan.FromSeconds(1), clock);
        owner.Retaining = table.Dispose; // Capacity acquired, slot not yet published.
        clock.FailOnSample = 1;
        try
        {
            table.Rent(Int32Codec.Instance, PendingCallKind.Unary, deadline, default, out _, owner);
            throw new InvalidOperationException("Expected the disposal clock failure.");
        }
        catch (Exception error) when (ReferenceEquals(error, clock.Failure)) { }

        if (table.Count != 0 || table.ActiveCount != 0 || owner.Completed != 1 ||
            owner.Observed != 1 || owner.References != 0)
            throw new InvalidOperationException("A registration published after disposal was stranded.");
    }

    [Test]
    public void DeadlineScanShouldPreserveClockFailureAndRetryUnclaimedSlot()
    {
        var clock = new FailingClock();
        var owner = new RecordingOwner();
        using var table = PendingRequestTableTestFixture.Create(2, owner, timeProvider: clock);
        var deadline = RpcDeadline.Create(TimeSpan.FromSeconds(1), clock);
        var first = table.Rent(Int32Codec.Instance, PendingCallKind.Unary, deadline, default, out var id);
        var second = table.Rent(Int32Codec.Instance, PendingCallKind.Unary, deadline, default, out _);
        clock.FailOnSample = 1;
        try
        {
            clock.TimerClock.Advance(TimeSpan.FromSeconds(1));
            throw new InvalidOperationException("Lost the application's clock failure.");
        }
        catch (Exception error) when (ReferenceEquals(error, clock.Failure)) { }

        if (!table.Contains(id) || owner.Completed != 1 || owner.Failures.Count != 0 ||
            !clock.TimerClock.HasActiveTimerAt(deadline.Timestamp))
            throw new InvalidOperationException("A failed sample must leave the request live and retryable.");
        ExpectDeadline(second);
        clock.TimerClock.Advance(TimeSpan.Zero);
        ExpectDeadline(first);
        if (owner.Completed != 2 || table.ActiveCount != 0)
            throw new InvalidOperationException("The unclaimed request never expired.");
    }

    [Test]
    public void DeadlineScanShouldKeepEarlierWakeupWhenClockFailsDuringComparison()
    {
        var clock = new FailingClock();
        var owner = new RecordingOwner();
        using var table = PendingRequestTableTestFixture.Create(4, owner, timeProvider: clock);
        var first = RpcDeadline.Create(TimeSpan.FromSeconds(1), clock);
        var far = RpcDeadline.Create(TimeSpan.FromSeconds(100), clock);
        var near = RpcDeadline.Create(TimeSpan.FromSeconds(2), clock);
        var trigger = table.Rent(Int32Codec.Instance, PendingCallKind.Unary, first, default, out _);
        var last = table.Rent(Int32Codec.Instance, PendingCallKind.Unary, far, default, out _);
        var next = table.Rent(Int32Codec.Instance, PendingCallKind.Unary, near, default, out _);

        // Scan the inline 1s request (hint and claim), 100s (hint and arm), then 2s
        // (hint and comparison). Fail only the comparison with the already armed 100s timer.
        clock.FailOnSample = 6;
        try
        {
            clock.TimerClock.Advance(TimeSpan.FromSeconds(1));
            throw new InvalidOperationException("Lost the clock failure during deadline comparison.");
        }
        catch (Exception error) when (ReferenceEquals(error, clock.Failure)) { }

        ExpectDeadline(trigger);
        if (owner.Completed != 1 || owner.Failures.Count != 0 || table.ActiveCount != 2 ||
            !clock.TimerClock.HasActiveTimerAt(near.Timestamp))
            throw new InvalidOperationException("The 100s timer displaced the earlier 2s wake-up.");
        clock.TimerClock.Advance(TimeSpan.FromSeconds(1));
        ExpectDeadline(next);
        if (last.AsValueTask().IsCompleted || !clock.TimerClock.HasActiveTimerAt(far.Timestamp))
            throw new InvalidOperationException("The 100s request lost its independent deadline.");
        clock.TimerClock.Advance(TimeSpan.FromSeconds(98));
        ExpectDeadline(last);
        if (owner.Completed != 3 || table.ActiveCount != 0 || table.Count != 0)
            throw new InvalidOperationException("The deadline scan lost a request.");
    }

    [Test]
    public void DeadlineScanShouldLeaveRegisteringCallLiveWhenItsWaitWouldBeInterrupted()
    {
        var clock = new ManualTimeProvider();
        var owner = new RecordingOwner();
        using var table = PendingRequestTableTestFixture.Create(1, owner, timeProvider: clock);
        var deadline = RpcDeadline.Create(TimeSpan.FromSeconds(1), clock);
        // An early completion leaves the old one-shot timer armed for the next registration.
        var first = table.Rent(Int32Codec.Instance, PendingCallKind.Unary, deadline, default, out var firstId);
        table.TryComplete(firstId, PendingCallCompletionReason.DeadlineExceeded);
        ExpectDeadline(first);

        Exception? scanFailure = null;
        var scanner = new Thread(() =>
        {
            try { clock.Advance(TimeSpan.FromSeconds(1)); }
            catch (Exception error) { scanFailure = error; }
        })
        { IsBackground = true };
        var timeout = TimeSpan.FromSeconds(5);
        var returnedDuringRegistration = false;
        owner.Registering = () =>
        {
            // Hold MarkRegistered until the scan returns. If it removes the slot and
            // waits for this thread, interrupt that wait while registration is still paused.
            scanner.Start();
            if (SpinWait.SpinUntil(() => !scanner.IsAlive || table.Count == 0, timeout) && scanner.IsAlive)
                scanner.Interrupt();
            returnedDuringRegistration = scanner.Join(timeout);
        };
        var next = table.Rent(Int32Codec.Instance, PendingCallKind.Unary, deadline, default, out var id, owner);
        if (!returnedDuringRegistration)
        {
            scanner.Join(timeout);
            throw new TimeoutException("The deadline scan waited for registration.");
        }
        if (!table.Contains(id) || table.ActiveCount != 1 || scanFailure is not null ||
            !clock.HasActiveTimerAt(deadline.Timestamp))
            throw new InvalidOperationException("The scan stranded an in-progress registration.", scanFailure);

        clock.Advance(TimeSpan.Zero);
        ExpectDeadline(next);
        if (owner.Completed != 2 || owner.Observed != 1 || owner.References != 0 ||
            table.ActiveCount != 0 || table.Count != 0)
            throw new InvalidOperationException("The registered call did not expire exactly once.");
    }

    private static void ExpectDeadline(RpcRequestOperation<int> operation)
    {
        var result = operation.AsValueTask();
        if (!result.IsCompleted)
            throw new InvalidOperationException("Expected an already completed request.");
        try { _ = result.GetAwaiter().GetResult(); }
        catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.DeadlineExceeded) { return; }
        throw new InvalidOperationException("Expected deadline expiry.");
    }

    [Test]
    [NotInParallel]
    public async Task InterruptedPageDetachMustStillCompleteAndRefundTheCall()
    {
        var owner = new RecordingOwner();
        using var table = PendingRequestTableTestFixture.Create(512, owner);
        var inline = table.Rent<int>(out var inlineId);
        var operation = table.Rent(Int32Codec.Instance, PendingCallKind.Unary, default, default, out var id, owner);
        for (var skip = 0; skip < 253; skip++)
            table.AllocateRequestId();
        var warm = table.Rent<int>(out var warmId);
        var payload = new ReadOnlySequence<byte>(new byte[] { 42, 0, 0, 0 });
        if (id != 2 || warmId != 256 || !table.Dispatch(inlineId, ref payload))
            throw new InvalidOperationException("Expected one non-warm call on page 0 and a warm page 1.");
        _ = await inline.AsValueTask();

        InterruptPageCleanup(table, () => table.Dispatch(id, ref payload), () => !table.Contains(id));
        if (!operation.AsValueTask().IsCompleted || await operation.AsValueTask() != 42 ||
            owner.Completed != 2 || owner.Observed != 1 || owner.References != 0 ||
            table.ActiveCount != 1 || table.Count != 1 || table.AttachedSlotCount != 256)
            throw new InvalidOperationException("Page interruption stranded a result, observer, page or permit.");
        if (!table.Dispatch(warmId, ref payload) || await warm.AsValueTask() != 42 || table.ActiveCount != 0)
            throw new InvalidOperationException("The other page did not remain independently usable.");
    }

    [Test]
    [NotInParallel]
    public void InterruptedCacheDropMustStillCloseTheSlotSignal()
    {
        using var table = PendingRequestTableTestFixture.Create(2);
        var first = table.Rent<int>(out var firstId);
        var second = table.Rent<int>(out var secondId);
        table.TryComplete(firstId, PendingCallCompletionReason.DeadlineExceeded);
        table.TryComplete(secondId, PendingCallCompletionReason.DeadlineExceeded);
        ExpectDeadline(first);
        ExpectDeadline(second);

        InterruptPageCleanup(table, table.Dispose, () => table.AttachedSlotCount == 2);
        var signalDisposed = typeof(PendingRequestTable)
            .GetField("_slotAvailableDisposed", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(table);
        if (signalDisposed is not 1 || table.AttachedSlotCount != 0 || table.ActiveCount != 0)
            throw new InvalidOperationException("An interrupted close left the cache or semaphore live.");
    }

    [Test]
    [NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public void InterruptedDeadlinePageDetachShouldReportCleanupAndPreserveClockFailure(bool failNextPage)
    {
        var clock = new FailingClock();
        var owner = new RecordingOwner();
        using var table = PendingRequestTableTestFixture.Create(512, owner, timeProvider: clock);
        var inline = table.Rent<int>(out var inlineId);
        var first = table.Rent(Int32Codec.Instance, PendingCallKind.Unary,
            RpcDeadline.Create(TimeSpan.FromSeconds(1), clock), default, out _);
        for (var skip = 0; skip < 253; skip++)
            table.AllocateRequestId();
        var later = RpcDeadline.Create(TimeSpan.FromSeconds(3), clock);
        var second = table.Rent(Int32Codec.Instance, PendingCallKind.Unary, later, default, out _);
        table.TryComplete(inlineId, PendingCallCompletionReason.DeadlineExceeded);
        ExpectDeadline(inline);

        // The first two samples check and claim page 0. Its scan pin is the last
        // reference. Interrupt that detach before the first sample on page 1.
        clock.FailOnSample = failNextPage ? 3 : 0;
        var failure = RunWithPageCleanupInterrupt(table,
            () => clock.TimerClock.Advance(TimeSpan.FromSeconds(1)), () => table.ActiveCount == 1);
        if (!ReferenceEquals(failure, failNextPage ? clock.Failure : null) ||
            owner.Failures is not [ThreadInterruptedException] || table.AttachedSlotCount != 256 ||
            second.AsValueTask().IsCompleted || !clock.TimerClock.HasActiveTimerAt(later.Timestamp))
            throw new InvalidOperationException("The page interrupt escaped or masked the next deadline.", failure);
        ExpectDeadline(first);
        clock.TimerClock.Advance(TimeSpan.FromSeconds(2));
        ExpectDeadline(second);
        if (table.ActiveCount != 0 || owner.Completed != 3)
            throw new InvalidOperationException("The timer did not retire each request exactly once.");
    }

    private static void InterruptPageCleanup(PendingRequestTable table, Action cleanup, Func<bool> reached)
    {
        var failure = RunWithPageCleanupInterrupt(table, cleanup, reached);
        if (failure is not ThreadInterruptedException)
            throw new InvalidOperationException("The original page cleanup interrupt was not preserved.", failure);
    }

    private static Exception? RunWithPageCleanupInterrupt(PendingRequestTable table, Action cleanup, Func<bool> reached)
    {
        var gate = typeof(PendingRequestTable)
            .GetField("_slotsInitializationGate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(table)!;
        var timeout = TimeSpan.FromSeconds(5);
        Exception? failure = null;
        var worker = new Thread(() =>
        {
            try { cleanup(); }
            catch (Exception error) { failure = error; }
        })
        { IsBackground = true };

        // Observe delivery before unlocking. Otherwise a successful monitor
        // acquisition could win the race with the requested interruption.
        var delivered = false;
        void OnException(object? sender, System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs args)
        {
            if (Thread.CurrentThread == worker && args.Exception is ThreadInterruptedException)
                Volatile.Write(ref delivered, true);
        }
        AppDomain.CurrentDomain.FirstChanceException += OnException;
        try
        {
            lock (gate)
            {
                worker.Start();
                if (!SpinWait.SpinUntil(() => reached() &&
                    (worker.ThreadState & ThreadState.WaitSleepJoin) != 0, timeout))
                    throw new TimeoutException("The cleanup worker did not reach the held page gate.");
                worker.Interrupt();
                if (!SpinWait.SpinUntil(() => Volatile.Read(ref delivered), timeout))
                    throw new TimeoutException("The page gate wait was not interrupted.");
            }
            if (!worker.Join(timeout))
                throw new TimeoutException("Page cleanup failed to resume after releasing the gate.");
        }
        finally { AppDomain.CurrentDomain.FirstChanceException -= OnException; }
        return failure;
    }

    [Test]
    [NotInParallel]
    public void InterruptedCancellationDisposalMustQuarantineThePendingCall()
    {
        using var cancellation = new CancellationTokenSource();
        using var table = PendingRequestTableTestFixture.Create(1);
        var observer = new RecordingOwner();
        Exception? workerFailure = null;
        CancellationTokenRegistration registration = default;
        var worker = new Thread(() =>
        {
            try
            {
                var operation = table.Rent(Int32Codec.Instance, PendingCallKind.Unary, default, default, out var id, observer);
                var original = PendingRequestTableTestFixture.CaptureSinglePendingCall(table);
                // Install a real registration whose callback cannot exit until this worker finishes.
                // Its Dispose must wait just as it would for a preempted table cancellation callback.
                original.GetType().GetField("_cancellationRegistration", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .SetValue(original, registration);
                Thread.CurrentThread.Interrupt();
                try
                {
                    table.TryComplete(id, PendingCallCompletionReason.DeadlineExceeded);
                    throw new InvalidOperationException("Expected the registration wait to be interrupted.");
                }
                catch (ThreadInterruptedException) { }

                ExpectDeadline(operation);
                if (observer.References != 0 || observer.Observed != 1 || table.ActiveCount != 0)
                    throw new InvalidOperationException("Quarantine leaked an observer or a capacity reservation.");

                var next = table.Rent<int>(out var nextId);
                var reused = ReferenceEquals(original, PendingRequestTableTestFixture.CaptureSinglePendingCall(table));
                table.TryComplete(nextId, PendingCallCompletionReason.DeadlineExceeded);
                ExpectDeadline(next);
                if (reused)
                    throw new InvalidOperationException("Reused an entry while its cancellation callback was running.");
            }
            catch (Exception error) { workerFailure = error; }
        })
        { IsBackground = true };

        var timeout = TimeSpan.FromSeconds(5);
        var timedOut = false;
        registration = cancellation.Token.UnsafeRegister(_ =>
        {
            worker.Start();
            timedOut = !worker.Join(timeout);
        }, null);
        cancellation.Cancel();
        registration.Dispose();
        if (timedOut)
        {
            worker.Join(timeout);
            throw new TimeoutException("The isolated registration wait was not interrupted.");
        }
        if (workerFailure is not null)
            throw new InvalidOperationException("Failed the cancellation registration lifetime check.", workerFailure);
    }

    private sealed class FailingClock : TimeProvider
    {
        internal readonly ManualTimeProvider TimerClock = new();
        internal readonly Exception Failure = new InvalidOperationException("Clock read failed.");
        internal int FailOnSample;
        internal Action? OnChange;
        internal Action? OnDispose;
        internal Func<ITimer, bool>? OverrideChange;
        internal Action? OnSample;
        public override long TimestampFrequency => TimerClock.TimestampFrequency;
        public override long GetTimestamp()
        {
            Interlocked.Exchange(ref OnSample, null)?.Invoke();
            if (FailOnSample > 0 && --FailOnSample == 0)
                throw Failure;
            return TimerClock.GetTimestamp();
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            => new Timer(this, TimerClock.CreateTimer(callback, state, dueTime, period));

        private sealed class Timer(FailingClock clock, ITimer inner) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                if (Interlocked.Exchange(ref clock.OverrideChange, null) is { } change)
                    return change(inner);
                Interlocked.Exchange(ref clock.OnChange, null)?.Invoke();
                return inner.Change(dueTime, period);
            }

            public void Dispose()
            {
                inner.Dispose();
                clock.OnDispose?.Invoke();
            }

            public ValueTask DisposeAsync() => inner.DisposeAsync();
        }
    }

    private sealed class Sink : IStreamDispatcher
    {
        public ValueTask DispatchAsync(ReadOnlySequence<byte> payload) => ValueTask.CompletedTask;
        public void Complete(bool isError, string? errorMessage) { }
        public void Complete(Exception? exception) { }
    }

    private sealed class RecordingOwner : IPendingCallOwner, IPendingCallCompletionObserver, IPendingCallObserverLifetime
    {
        internal readonly List<Exception> Failures = [];
        internal int Completed;
        internal int References;
        internal int Observed;
        internal Action? Registering;
        internal Action? Retaining;

        public void OnPendingCallRegistered() => Registering?.Invoke();
        public void OnProducerCancellationCallbackFailed(Exception exception) { }
        public void OnDeadlineCompletionFailed(Exception exception)
        {
            Failures.Add(exception);
            throw new InvalidOperationException("Diagnostics must not interrupt the timer.");
        }

        public void OnResponseObserved() { }
        public void RetainPendingCall()
        {
            References++;
            Retaining?.Invoke();
        }
        public void ReleasePendingCall() => References--;
        void IPendingCallCompletionObserver.OnPendingCallCompleted(in PendingCallCompletion completion) => Observed++;
        void IPendingCallOwner.OnPendingCallCompleted(in PendingCallCompletion completion) => Completed++;
    }

    private sealed class ThrowAfterPostContext : SynchronizationContext
    {
        private readonly int _thread = Environment.CurrentManagedThreadId;
        internal readonly Exception Failure = new InvalidOperationException("Post failed after consumption.");
        internal int Calls;
        internal int Result;
        internal Exception? Error;

        internal ThrowAfterPostContext(RpcRequestOperation<int> operation)
        {
            var awaiter = operation.AsValueTask().GetAwaiter();
            var previous = Current;
            try
            {
                SetSynchronizationContext(this);
                awaiter.UnsafeOnCompleted(() =>
                {
                    Calls++;
                    try { Result = awaiter.GetResult(); }
                    catch (Exception error) { Error = error; }
                });
            }
            finally { SetSynchronizationContext(previous); }
        }

        public override void Post(SendOrPostCallback callback, object? state)
        {
            callback(state);
            // Never throw on a background worker if dispatch ceases to be synchronous.
            if (Environment.CurrentManagedThreadId == _thread)
                throw Failure;
        }
    }

    private sealed class FailingOwner : IPendingCallOwner, IPendingCallCompletionObserver,
        IPendingCallObserverLifetime, IBuiltinWireRetryObserver
    {
        internal readonly Exception ObserverFailure = new InvalidOperationException("observer");
        internal readonly Exception OwnerFailure = new InvalidOperationException("owner");
        internal readonly Exception ReleaseFailure = new InvalidOperationException("release");
        internal readonly Exception IdleFailure = new InvalidOperationException("idle");
        internal int References;
        internal int Retries;

        public bool WireRetryIsArmed => true;
        public bool RequiresRemoteException => false;
        public void MarkReportedWireRetry() => Retries++;
        public void OnResponseObserved() { }
        public void OnPendingCallRegistered() { }
        public void OnProducerCancellationCallbackFailed(Exception exception) { }
        public void RetainPendingCall() => References++;
        public void ReleasePendingCall()
        {
            References--;
            throw ReleaseFailure;
        }

        void IPendingCallCompletionObserver.OnPendingCallCompleted(in PendingCallCompletion completion)
            => throw ObserverFailure;
        void IPendingCallOwner.OnPendingCallCompleted(in PendingCallCompletion completion)
            => throw OwnerFailure;
        public void OnPendingCallCapacityIdle() => throw IdleFailure;
    }
}
