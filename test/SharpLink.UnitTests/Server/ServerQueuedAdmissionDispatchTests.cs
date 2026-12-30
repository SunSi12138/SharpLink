using System.Buffers.Binary;
using System.Diagnostics.Metrics;
using System.IO.Pipelines;
using System.Linq;
using Microsoft.Extensions.Logging;
using SharpLink.Server;

namespace SharpLink.UnitTests.Server;

public partial class SharpLinkServerInvocationTests
{
    [Test]
    [NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DetachedAdmissionIsolatesQueuedAndRejectedRequestContexts(bool oneWay)
    {
        var output = new Pipe();
        using var logs = new SharpLinkServerRequestScopeReviewTests.ScopeCaptureLoggerFactory();
        var serviceLogger = logs.CreateLogger("queued-dispatch");
        var ambient = new AsyncLocal<int>();
        var measurements = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = static (instrument, meter) =>
        {
            if (instrument.Meter.Name == "SharpLink" && instrument.Name == "sharplink.admission.queue.duration")
                meter.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<double>((_, _, _, _) =>
        {
            if (ambient.Value != 2)
                return;
            Interlocked.Increment(ref measurements);
            // This runs immediately before publication. The resumed handler must
            // still see the context captured when it registered its wait.
            ambient.Value = -2;
        });
        listener.Start();
        var stub = new AdmissionProbeStub(oneWay, () =>
        {
            serviceLogger.LogWarning("handler context {Ambient}", ambient.Value);
            ambient.Value = -1;
        });
        await using var harness = new ServerDispatchHarness(stub, output.Writer, 1024, loggerFactory: logs);
        harness.Server.EnableAdmissionControl(options =>
        {
            options.Global.UseConcurrency(1);
            options.QueueOneWayCalls = true;
            options.MaxQueuedCalls = 1;
            options.MaxQueuedBytes = 1024;
            options.MaxQueueDelay = TimeSpan.FromSeconds(30);
        }).RequirePublished();
        var program = harness.Server.CurrentAdmissionProgramForTests!;
        var controller = program.Controller;
        var flags = ProtocolV2FrameFlags.Cancellable;
        if (oneWay)
            flags |= ProtocolV2FrameFlags.OneWay;
        try
        {
            for (var id = 1; id <= 3; id++)
            {
                ambient.Value = id;
                Ensure(harness.LaunchDetached(id, flags).IsCompletedSuccessfully && ambient.Value == id,
                    "the transport must regain its own context immediately after each launch");
            }
            Ensure(controller.ActivePermits == 1 && controller.QueuedCalls == 1 && stub.Invocations == 1 &&
                   harness.Connection.CallCancellations.Count == 2 && program.ActiveUses == 2,
                "the third request must leave the active call and queued follower alone");
        }
        finally
        {
            ambient.Value = 42;
            stub.Holder.Complete();
        }

        var timeout = TimeSpan.FromSeconds(5);
        Ensure(SpinWait.SpinUntil(() => logs.Snapshot().DisposeCount == 3, timeout),
            "all detached observers must release their request scopes");
        Ensure(Volatile.Read(ref measurements) == 1, "the follower must report one wait in its own context");
        var entries = logs.Logs.Where(entry => entry.Message.StartsWith("handler context ", StringComparison.Ordinal)).ToArray();
        Ensure(entries.Length == 2 && ambient.Value == 42 && logs.Snapshot().MaxDepth == 1,
            "the queue-full request must neither enter a handler nor inherit a sibling scope");
        for (var id = 1; id <= 2; id++)
        {
            var entry = entries[id - 1];
            Ensure(entry.Message == $"handler context {id}" && entry.Scopes.SequenceEqual(new[] { $"RequestId:{id}" }),
                "each handler must run in its original request context");
        }
        Ensure(stub.Holder.Consumptions == 1 && stub.Follower.Consumptions == 1 &&
               controller.ActivePermits == 0 && controller.QueuedCalls == 0 && controller.QueuedBytes == 0 &&
               program.ActiveUses == 0 && program.DuplicateReleaseAttempts == 0 &&
               harness.Connection.CallCancellations.Count == 0 && harness.Connection.PreparedBindings.Snapshot().Users == 0,
            "each detached receipt and all its owners must retire exactly once");
        await harness.Session.FlushSendQueueAsync().AsTask().WaitAsync(timeout);
        await output.Reader.CompleteAsync();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AdmissionDefersInvocationTokensAndConsumesQueuedResultsOnce(bool oneWay)
    {
        var output = new Pipe();
        var stub = new AdmissionProbeStub(oneWay);
        await using var harness = new ServerDispatchHarness(stub, output.Writer, 1024);
        var calls = harness.Connection.CallCancellations;
        var flags = ProtocolV2FrameFlags.Cancellable;
        if (oneWay)
            flags |= ProtocolV2FrameFlags.OneWay;

        var selections = 0;
        var deferred = 0;
        harness.Server.EnableAdmissionControl(options =>
        {
            options.QueueOneWayCalls = true;
            options.MaxQueuedCalls = 1;
            options.MaxQueuedBytes = 1024;
            options.MaxQueueDelay = TimeSpan.FromSeconds(10);
            options.UsePartition(_ =>
            {
                // Selection runs synchronously after call tracking, before any grant or wait.
                if (calls.TryGetValue(++selections, out var state) && !state.InvocationToken.CanBeCanceled)
                    deferred++;
                return "same-partition";
            }, partition => partition.UseConcurrency(1));
        }).RequirePublished();
        var program = harness.Server.CurrentAdmissionProgramForTests!;
        var controller = program.Controller;
        var timeout = TimeSpan.FromSeconds(5);
        var holder = harness.Dispatch(1, flags).AsTask();
        Task follower;
        CancellationToken followerToken;
        try
        {
            Ensure(!holder.IsCompleted && calls.TryGetValue(1, out var active) &&
                   active.InvocationToken.CanBeCanceled && active.InvocationToken == stub.FirstToken,
                "the immediate grant must supply a fresh token to its handler");
            var canceled = harness.Dispatch(2, flags).AsTask();
            Ensure(calls.TryGetValue(2, out var waiting), "the waiting request must stay tracked");
            var canceledToken = waiting.InvocationToken;
            Ensure(!canceled.IsCompleted && canceledToken.CanBeCanceled && controller.QueuedCalls == 1,
                "the actual wait must be cancellable before a handler can run");
            await harness.Dispatch(3, flags).AsTask().WaitAsync(timeout);
            Ensure(selections == 3 && deferred == 3 && !calls.TryGetValue(3, out _) &&
                   controller.QueuedCalls == 1 && controller.ActivePermits == 1 && stub.Invocations == 1,
                "queue-full rejection must leave the holder and waiter intact");
            var cancelLease = waiting.CaptureLease(2);
            Ensure(cancelLease.TryAcquire(), "the cancellation frame must pin this generation");
            try { Ensure(cancelLease.State.TryCancel(ServerCallCancellationReason.RemoteCancel), "queued cancel must win"); }
            finally { cancelLease.ReleaseUse(); }
            await canceled.WaitAsync(timeout);
            Ensure(canceledToken.IsCancellationRequested && !stub.FirstToken.IsCancellationRequested &&
                   controller.QueuedCalls == 0 && controller.QueuedBytes == 0 && !calls.TryGetValue(2, out _),
                "canceling the waiter must release only its queue charge and call state");

            follower = harness.Dispatch(4, flags).AsTask();
            Ensure(calls.TryGetValue(4, out var queued), "the next waiter must own its call state");
            followerToken = queued.InvocationToken;
            Ensure(!follower.IsCompleted && followerToken.CanBeCanceled && followerToken != canceledToken &&
                   followerToken != stub.FirstToken && !followerToken.IsCancellationRequested,
                "a new wait must never reuse an earlier invocation source");
        }
        finally
        {
            stub.Holder.Complete();
        }

        await Task.WhenAll(holder, follower).WaitAsync(timeout);
        Ensure(stub.Invocations == 2 && stub.SecondToken == followerToken &&
               stub.Holder.Consumptions == 1 && stub.Follower.Consumptions == 1,
            "both the suspended and already-completed handler results must be consumed once");
        Ensure(controller.ActivePermits == 0 && controller.QueuedCalls == 0 && controller.QueuedBytes == 0 &&
               program.ActiveUses == 0 && harness.GlobalActiveCalls == 0 && harness.Connection.ActiveCalls == 0 &&
               harness.Connection.PreparedBindings.Snapshot().Users == 0,
            "all dispatch, binding, program and admission owners must be released");
        await harness.Session.FlushSendQueueAsync().AsTask().WaitAsync(timeout);
        await output.Reader.CompleteAsync();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task QueuedStreamRouteExhaustionConsumesCancellationOrRacingGrant(bool grantBeforeFailure)
    {
        var output = new Pipe();
        var stub = new QueuedStreamCapacityStub();
        await using var harness = new ServerDispatchHarness(stub, output.Writer, 1024, maxConcurrentStreams: 1);
        harness.Server.EnableAdmissionControl(options =>
        {
            options.Global.UseConcurrency(1);
            options.MaxQueuedCalls = 1;
            options.MaxQueuedBytes = 1024;
            options.MaxQueueDelay = TimeSpan.FromSeconds(30);
        }).RequirePublished();
        var program = harness.Server.CurrentAdmissionProgramForTests!;
        var controller = program.Controller;
        var limiter = controller.GlobalConcurrencyStateForTests!;
        var calls = harness.Connection.CallCancellations;
        var timeout = TimeSpan.FromSeconds(5);
        var holder = harness.Dispatch(1, ProtocolV2FrameFlags.Cancellable).AsTask();
        var publish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            Ensure(!holder.IsCompleted && harness.Session.StreamManager.ActiveStreamCount == 1 &&
                   controller.ActivePermits == 1 && program.ActiveUses == 1,
                "the first client stream must hold both the route and the admission permit");
            if (grantBeforeFailure)
            {
                // Grant after enqueue but hold the receipt before publication. The
                // first handler still owns the only route when registration fails.
                limiter.BeforeWaiterRegistrationForTests = () =>
                {
                    limiter.Resize(2);
                    limiter.GrantWaitersAfterTargetCommit();
                };
            }
            program.Kernel.QueueReleaseForTests = released =>
            {
                if (released)
                    return Task.CompletedTask;
                releasing.TrySetResult();
                return publish.Task;
            };

            var rejected = harness.Dispatch(2, ProtocolV2FrameFlags.Cancellable).AsTask();
            Ensure(harness.Session.PublishedFailure is SharpLinkException { Code: SharpLinkErrorCode.ResourceExhausted },
                "exceeding the route limit must still fault the peer");
            await releasing.Task.WaitAsync(timeout);
            Ensure(!rejected.IsCompleted && calls.TryGetValue(2, out var waiting) &&
                   waiting.Reason == ServerCallCancellationReason.PreAdmissionStreamResourceExhausted &&
                   controller.ActivePermits == (grantBeforeFailure ? 2 : 1) && program.ActiveUses == 2,
                "the failed registration must join its own pending admission result");

            publish.TrySetResult();
            await rejected.WaitAsync(timeout);
            Ensure(!calls.TryGetValue(2, out _) && controller.QueuedCalls == 0 && controller.QueuedBytes == 0 &&
                   limiter.WaitingCount == 0 && limiter.ActiveCount == 1 && controller.ActivePermits == 1 &&
                   program.ActiveUses == 1 && stub.Invocations == 1,
                "the rejected request must release its queue charge, any racing grant and its program use");
        }
        finally
        {
            publish.TrySetResult();
            limiter.BeforeWaiterRegistrationForTests = null;
            program.Kernel.QueueReleaseForTests = null;
            stub.Release.TrySetResult();
            await holder.WaitAsync(timeout);
        }
        Ensure(calls.Count == 0 && limiter.ActiveCount == 0 && controller.ActivePermits == 0 &&
               program.ActiveUses == 0 && program.DuplicateReleaseAttempts == 0 &&
               harness.Session.StreamManager.ActiveStreamCount == 0 && harness.GlobalActiveCalls == 0 &&
               harness.Connection.PreparedBindings.Snapshot().Users == 0,
            "the disconnected session must release both requests exactly once");
        await output.Reader.CompleteAsync();
    }

    [Test]
    [Arguments(false, true, false)]
    [Arguments(false, false, true)]
    [Arguments(false, true, true)]
    [Arguments(true, true, true)]
    public async Task QueuedRouteCleanupFaultsPreserveErrorsAndDrainAdmission(
        bool grantBeforeFailure, bool failWriter, bool failClock)
    {
        var output = new Pipe();
        await using var harness = new ServerDispatchHarness(
            new QueuedStreamCapacityStub(), output.Writer, 1024, maxConcurrentStreams: 1);
        harness.Server.EnableAdmissionControl(options =>
        {
            options.Global.UseConcurrency(1);
            options.MaxQueuedCalls = 1;
            options.MaxQueuedBytes = 1024;
            options.MaxQueueDelay = TimeSpan.FromSeconds(30);
        }).RequirePublished();
        var program = harness.Server.CurrentAdmissionProgramForTests!;
        var controller = program.Controller;
        var limiter = controller.GlobalConcurrencyStateForTests!;
        var context = new AdmissionRequestContext(803, 1, RpcMethodKind.ClientStreaming, "test", null, null);
        var holder = await controller.AcquireAsync(context, 16, false, default, default);
        using var held = holder.Lease!;
        var writer = new ReservationWriter(failWriter);
        var clock = new ReservationClock(failClock);
        var state = ServerCallCancellationState.Rent(2, RpcDeadline.FromTimestamp(1), clock,
            default, default, supportsCooperativeCancellation: true);
        var calls = harness.Connection.CallCancellations;
        Ensure(program.TryAcquireUse(), "the pending call must own a program use");
        state.AttachAdmissionProgramUse(program);
        calls.Set(2, state);
        var token = state.InvocationToken;
        var publish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        program.Kernel.QueueReleaseForTests = released => released ? Task.CompletedTask : publish.Task;
        if (grantBeforeFailure)
            limiter.BeforeWaiterRegistrationForTests = held.Dispose;

        try
        {
            var pending = controller.AcquireAsync(context, 16, true, default, token);
            Ensure(!pending.IsCompleted && controller.QueuedCalls == 1 &&
                   limiter.WaitingCount == (grantBeforeFailure ? 0 : 1),
                "the real queue must hold the receipt until publication");
            var payload = new QueuedAdmissionPayload(new ServerRetainedAdmissionPayload(
                harness.Session.RuntimeContext.Buffers, writer, null));
            // The first route fits. Installing the second faults this session.
            var failure = harness.Server.TryReserveQueuedAdmissionRequestStreams(
                harness.Connection, 2, 2, state, payload);
            var finish = SharpLinkServer.FinishRejectedQueuedAdmissionAsync(
                pending, harness.Connection, 2, calls, state, oneWay: false, failure).AsTask();
            var expectedReason = failClock
                ? ServerCallCancellationReason.PreAdmissionStreamResourceExhausted
                : ServerCallCancellationReason.DeadlineExceeded;
            Ensure(!finish.IsCompleted && token.IsCancellationRequested && clock.Reads == 1 &&
                   state.Reason == expectedReason,
                "cleanup must signal the waiter even when the clock fails, preserving a readable deadline");
            publish.TrySetResult();

            try
            {
                await finish.WaitAsync(TimeSpan.FromSeconds(5));
                throw new Exception("cleanup errors must reach the observer");
            }
            catch (AggregateException reported)
            {
                var errors = reported.Flatten().InnerExceptions;
                Ensure(harness.Session.PublishedFailure is SharpLinkException { Code: SharpLinkErrorCode.ResourceExhausted } original &&
                       errors.Contains(original) && errors.Contains(writer.Failure) == failWriter &&
                       errors.Contains(clock.Failure) == failClock && errors.Count == (failWriter && failClock ? 3 : 2),
                    "the observer must receive the original registration error and each cleanup failure once");
            }
            Ensure(writer.Returns == 1 && calls.Count == 0 && program.ActiveUses == 0 &&
                   program.DuplicateReleaseAttempts == 0 && controller.QueuedCalls == 0 && controller.QueuedBytes == 0 &&
                   limiter.WaitingCount == 0 && controller.ActivePermits == (grantBeforeFailure ? 0 : 1) &&
                   limiter.ActiveCount == controller.ActivePermits && harness.Session.StreamManager.ActiveStreamCount == 0,
                "all failed call ownership including a racing grant must be released exactly once");
        }
        finally
        {
            publish.TrySetResult();
            limiter.BeforeWaiterRegistrationForTests = null;
            program.Kernel.QueueReleaseForTests = null;
        }
        await output.Reader.CompleteAsync();
    }

    [Test]
    [NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task QueuedContextFailureCannotRetireTheNextRental(bool payload)
    {
        var output = new Pipe();
        var failure = new IOException("failed to read the queued endpoint");
        var armed = false;
        var stub = new SynchronouslyRespondingStub(hasResponsePayload: payload);
        await using var harness = new ServerDispatchHarness(stub, output.Writer, 1024,
            interceptedEndpoint: () => armed ? throw failure : null);
        harness.Server.EnableAdmissionControl(options => options.Global.UseConcurrency(1)).RequirePublished();
        var program = harness.Server.CurrentAdmissionProgramForTests!;
        var context = new AdmissionRequestContext(harness.Method.ContractId, harness.Method.MethodId, harness.Method.Kind,
            "test", null, null);
        var decision = await program.Controller.AcquireAsync(context, ProtocolV3Constants.RequestPrefixBytes, false, default, default);
        // The harness installs its only method in the first slot of a fresh session.
        var route = RpcRouteId.Pack(1, 1);
        var preparation = harness.Connection.PreparedBindings.BorrowDispatch(route, out var binding);
        Ensure(preparation.IsBound && preparation.HasMethod, "the queued method must have a live route");
        var prefix = new byte[ProtocolV3Constants.RequestPrefixBytes];
        BinaryPrimitives.WriteUInt64LittleEndian(prefix, route.RawValue);
        var calls = harness.Connection.CallCancellations;
        var state = ServerCallCancellationState.Rent(1, default, TimeProvider.System, default, default, true);
        Ensure(program.TryAcquireUse(), "the original call must own its admission program");
        state.AttachAdmissionProgramUse(program);
        calls.Set(1, state);
        var original = state.CaptureLease(1);
        ServerCallCancellationState? replacement = null;
        var writer = new ReservationWriter(fail: false)
        {
            Payload = prefix,
            // Reenter between physical cleanup and queue rollback on the same pool shard.
            // A different connection may reuse the request id as well as the state.
            OnReturn = () => replacement = ServerCallCancellationState.Rent(
                1, default, TimeProvider.System, default, default, true)
        };
        var flags = ProtocolV2FrameFlags.Cancellable;
        if (payload)
            flags |= ProtocolV2FrameFlags.HasReturn;
        try
        {
            armed = true;
            try
            {
                using (binding)
                    await harness.Server.AwaitRpcAdmissionAsync(ValueTask.FromResult(decision),
                        new QueuedAdmissionPayload(writer), harness.Connection, 1, flags, calls, default,
                        state, program, binding, preparation.Facts, preparation.ModuleCancellation);
                throw new Exception("the queued observer must receive the setup failure");
            }
            catch (IOException error) when (ReferenceEquals(error, failure)) { }
            Ensure(writer.Returns == 1 && ReferenceEquals(replacement, state) && !original.TryAcquire(),
                "payload release must reacquire the exact retired state with a new generation");
            var next = replacement!.CaptureLease(1);
            Ensure(next.TryAcquire(), "queue rollback must leave the new generation usable");
            next.ReleaseUse();
            Ensure(calls.Count == 0 && program.ActiveUses == 0 && program.DuplicateReleaseAttempts == 0 &&
                   program.Controller.ActivePermits == 0 && harness.GlobalActiveCalls == 0 &&
                   harness.Connection.ActiveCalls == 0 && harness.Connection.PreparedBindings.Snapshot().Users == 0,
                "the original call must release its dispatch, binding and admission owners");
        }
        finally
        {
            armed = false;
            replacement?.Dispose();
        }
        await output.Reader.CompleteAsync();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task QueuedSetupFaultPreservesPinnedOwnershipAndCleanupErrors(bool pin)
    {
        var output = new Pipe();
        var armed = false;
        var failure = new IOException("failed to read the queued endpoint");
        using var logs = new CaptureLoggerFactory();
        await using var harness = new ServerDispatchHarness(new SynchronouslyRespondingStub(), output.Writer, 1024,
            loggerFactory: logs, interceptedEndpoint: () => armed ? throw failure : null);
        harness.Server.EnableAdmissionControl(options =>
        {
            options.Global.UseConcurrency(1);
            options.MaxQueuedCalls = 1;
            options.MaxQueuedBytes = 1024;
            options.MaxQueueDelay = TimeSpan.FromSeconds(30);
        }).RequirePublished();
        var program = harness.Server.CurrentAdmissionProgramForTests!;
        var controller = program.Controller;
        using var holder = controller.GlobalConcurrencyStateForTests!.AttemptAcquire(1);
        var pending = harness.Dispatch(1, ProtocolV2FrameFlags.HasReturn | ProtocolV2FrameFlags.Cancellable);
        Ensure(!pending.IsCompleted && controller.QueuedCalls == 1, "logical admission must suspend this request");
        Ensure(harness.Connection.CallCancellations.TryGetValue(1, out var state), "the waiter must be tracked");
        var observer = state.CaptureLease(1);
        var writer = new ReservationWriter(fail: !pin);
        state.AttachPayloadOwner(harness.Session.RuntimeContext.Buffers, writer);
        if (pin)
            Ensure(observer.TryAcquire(), "the observer must pin the queued generation");
        try
        {
            armed = true;
            holder.Dispose();
            await pending.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Ensure(!observer.TryAcquire() && harness.Connection.CallCancellations.Count == 0 &&
                   harness.GlobalActiveCalls == 0 && harness.Connection.ActiveCalls == 0 &&
                   harness.Connection.PreparedBindings.Snapshot().Users == 0,
                "a disposed request must reject new observers even while an existing observer pins it");
            var error = logs.ErrorEntries.Single().Exception;
            if (pin)
            {
                Ensure(ReferenceEquals(error, failure) && writer.Returns == 0 && program.ActiveUses == 1,
                    "the observer must retain physical ownership after receiving the original error");
            }
            else
            {
                Ensure(error is AggregateException aggregate &&
                       aggregate.InnerExceptions.SequenceEqual(new[] { failure, writer.Failure }),
                    "the dispatch observer must receive the setup and cleanup errors once, in order");
            }
        }
        finally
        {
            armed = false;
            if (pin)
                observer.ReleaseUse();
        }
        Ensure(writer.Returns == 1 && controller.ActivePermits == 0 && controller.QueuedCalls == 0 &&
               controller.QueuedBytes == 0 && program.ActiveUses == 0 && program.DuplicateReleaseAttempts == 0,
            "the final owner must retire all queued resources exactly once");
        await output.Reader.CompleteAsync();
    }

    private sealed class ReservationClock(bool fail) : TimeProvider
    {
        internal Exception Failure { get; } = new InvalidOperationException("reservation clock failed");
        internal int Reads { get; private set; }

        public override long GetTimestamp()
        {
            Reads++;
            return fail ? throw Failure : 1;
        }
    }

    private sealed class ReservationWriter(bool fail) : IRpcByteBufferWriter
    {
        internal Exception Failure { get; } = new InvalidOperationException("reservation writer failed");
        internal int Returns { get; private set; }
        internal Action? OnReturn { get; init; }
        internal byte[] Payload { get; init; } = [];
        public int WrittenCount => Payload.Length;
        public ReadOnlyMemory<byte> WrittenMemory => Payload;
        public Span<byte> WrittenSpan => Payload;
        public int Capacity => Payload.Length;
        public void Advance(int count) => throw new NotSupportedException();
        public Memory<byte> GetMemory(int sizeHint = 0) => throw new NotSupportedException();
        public Span<byte> GetSpan(int sizeHint = 0) => throw new NotSupportedException();
        public void Clear() => throw new NotSupportedException();

        public void Dispose()
        {
            Returns++;
            OnReturn?.Invoke();
            if (fail)
                throw Failure;
        }
    }

    private sealed class QueuedStreamCapacityStub : IRpcStub
    {
        private const long ContractId = 803;
        internal int Invocations { get; private set; }
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool TryPrepareMethod(long methodId, out RpcGeneratedPreparedMethod method)
        {
            method = methodId == 1
                ? new(new RpcMethodDescriptor(ContractId, methodId, RpcMethodKind.ClientStreaming,
                    false, true, false, null, ClientStreamCount: 1)
                { SupportsCancellation = true }, Execute)
                : default;
            return methodId == 1;
        }

        private ValueTask Execute(object service, IRpcGeneratedServerBridge bridge, in RpcMethodDescriptor method,
            long requestId, ReadOnlySequence<byte> args, IBufferWriter<byte>? output,
            CancellationToken cancellationToken, in RpcGeneratedEntryDeadline entryDeadline)
        {
            Invocations++;
            _ = bridge.CreateInboundStream(requestId, 1, Int32Codec.Instance, false, cancellationToken);
            return new ValueTask(Release.Task);
        }
    }

    [Test]
    public void QueueBudgetRejectionsReuseExactWireMessages()
    {
        foreach (var reason in new[] { "queue_count", "queue_bytes" })
        {
            var message = SharpLinkResourceExhaustion.FormatAdmissionRejectionMessage("admission_queue", "queue", reason);
            Ensure(message == $"Server admission rejected the call (admission_queue; queue/{reason})." &&
                   ReferenceEquals(message, SharpLinkResourceExhaustion.FormatAdmissionRejectionMessage("admission_queue", "queue", reason)),
                "queue budget errors must reuse their exact wire message");
        }
        Ensure(SharpLinkResourceExhaustion.FormatAdmissionRejectionMessage("admission_concurrency", "method", "concurrency") ==
               "Server admission rejected the call (admission_concurrency; method/concurrency).",
            "limiter rejections must retain the original scope and reason");
    }

    private sealed class AdmissionProbeStub(bool oneWay, Action? onInvoke = null, bool hasInput = false) : IRpcStub
    {
        private const long ContractId = 802;
        internal int Invocations { get; private set; }
        internal CancellationToken FirstToken { get; private set; }
        internal CancellationToken SecondToken { get; private set; }
        internal PayloadCompletionSource Holder { get; } = new();
        internal PayloadCompletionSource Follower { get; } = new();

        public bool TryPrepareMethod(long methodId, out RpcGeneratedPreparedMethod method)
        {
            method = methodId == 1
                ? new(new RpcMethodDescriptor(ContractId, methodId,
                    oneWay ? RpcMethodKind.OneWay : RpcMethodKind.Unary, false, hasInput, false, null,
                    ClientStreamCount: hasInput ? 1 : 0)
                { SupportsCancellation = true }, Execute)
                { SupportsUnaryInterception = true }
                : default;
            return methodId == 1;
        }

        private ValueTask Execute(object service, IRpcGeneratedServerBridge bridge, in RpcMethodDescriptor method,
            long requestId, ReadOnlySequence<byte> args, IBufferWriter<byte>? output,
            CancellationToken cancellationToken, in RpcGeneratedEntryDeadline entryDeadline)
        {
            if (!entryDeadline.HasTypedInterceptors)
                return InvokeCore(cancellationToken);
            var pending = ((IRpcGeneratedUnaryServerBridge)bridge)
                .InvokeUnary<RpcEmptyRequest, SharpLinkNoResponse, ProbeTerminal>(
                    in method, requestId, default, cancellationToken, in entryDeadline, new(this, cancellationToken));
            return RpcGeneratedUnaryInterceptors.WriteCompletionAsync(pending);
        }

        private readonly struct ProbeTerminal(AdmissionProbeStub owner, CancellationToken token)
            : IRpcGeneratedUnaryTerminal<RpcEmptyRequest, SharpLinkNoResponse>
        {
            public ValueTask<SharpLinkNoResponse> InvokeAsync(RpcEmptyRequest request, SharpLink.Sdk.SharpLinkMetadata? metadata)
                => RpcGeneratedUnaryInterceptors.ReadCompletionAsync(owner.InvokeCore(token));
        }

        private ValueTask InvokeCore(CancellationToken cancellationToken)
        {
            onInvoke?.Invoke();
            if (++Invocations == 1)
            {
                FirstToken = cancellationToken;
                return Holder.Task;
            }
            SecondToken = cancellationToken;
            Follower.Complete();
            return Follower.Task;
        }
    }
}
