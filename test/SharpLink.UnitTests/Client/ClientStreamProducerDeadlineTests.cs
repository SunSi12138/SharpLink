using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO.Pipelines;
using System.Reflection;
using SharpLink.Client;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.UnitTests.Client;

public partial class ClientStreamProducerDeadlineTests
{
    [Test]
    public async Task ExpiredCallShouldNotReenterProducerBeforeDeadlineTimerRuns()
    {
        var timeProvider = new ManualTimeProvider();
        var transport = new TestClientTransportFactory();
        await using var client = ClientBuilderTestHelper.Build(
            transport,
            builder => builder.UseTimeProvider(timeProvider));
        await client.ConnectAsync();

        var connection = GetOnlyReadyConnection(client);
        var deadline = RpcDeadline.Create(TimeSpan.FromSeconds(1), timeProvider);
        var codec = client.RuntimeContext.Codecs.GetCodec<int>();
        var operation = connection.PendingCalls.Rent(
            codec,
            PendingCallKind.ClientStreaming,
            deadline,
            CancellationToken.None,
            out var requestId,
            hasResponsePayload: true,
            responseNullable: false);
        var producerToken = connection.PendingCalls.GetProducerCancellationToken(requestId);
        var producer = new MoveNextProbeStream();

        // Cross the monotonic boundary without running the pending-call deadline timer. The
        // producer-side re-entry claimant, not timer scheduling, must stop the next MoveNextAsync.
        timeProvider.AdvanceWithoutRunningTimers(TimeSpan.FromSeconds(1));
        var sendFailure = await CaptureSharpLinkExceptionAsync(
            connection.SendClientStreamAsync(
                requestId,
                0,
                producer,
                codec,
                producerToken));

        Ensure(sendFailure.Code == SharpLinkErrorCode.DeadlineExceeded,
            "producer re-entry after the frozen deadline must fail as DeadlineExceeded");
        Ensure(producer.MoveNextCalls == 0,
            "an expired call must not invoke user MoveNextAsync before observing its terminal owner");

        var operationFailure = await CaptureSharpLinkExceptionAsync(
            operation.AsValueTask().AsTask());
        Ensure(operationFailure.Code == SharpLinkErrorCode.DeadlineExceeded,
            "the owning pending operation must publish the same deadline terminal");
    }

    [Test]
    public async Task StreamCodecCapabilityShouldBeReadOncePerClientStream()
    {
        var transport = new TestClientTransportFactory();
        await using var client = ClientBuilderTestHelper.Build(transport);
        await client.ConnectAsync();

        var connection = GetOnlyReadyConnection(client);
        var responseCodec = client.RuntimeContext.Codecs.GetCodec<int>();
        _ = connection.PendingCalls.Rent(
            responseCodec,
            PendingCallKind.ClientStreaming,
            default,
            CancellationToken.None,
            out var requestId,
            hasResponsePayload: true,
            responseNullable: false);
        var producerToken = connection.PendingCalls.GetProducerCancellationToken(requestId);
        var codec = new CountingNonExactSizedIntCodec();

        await connection.SendClientStreamAsync(
            requestId,
            0,
            Values(1, 2, 3),
            codec,
            producerToken);

        Ensure(codec.CanExactSizeReadCount == 1,
            "the client stream must read CanExactSize once for the whole stream");
        Ensure(codec.TryGetEncodedSizeCount == 0,
            "a codec that cannot exact-size must never enter per-item sizing");
        Ensure(codec.SerializeCount == 3,
            "the unsized client stream must still serialize every item exactly once");
    }

    [Test]
    public async Task ExactSizeClientStreamShouldHoistCapabilityAndWaitForCreditBeforeSerializeSized()
    {
        const int itemCount = 3;
        const int flowWindowBytes = itemCount * sizeof(int);

        await using var owner = ClientBuilderTestHelper.Build(new TestClientTransportFactory());
        var runtimeContext = (SharpLinkRuntimeContext)owner.RuntimeContext;
        var input = new Pipe();
        var output = new Pipe();
        await using var session = RpcSessionTestFixture.CreateSessionOverTestTransport(
            "client-stream-sized-capability-hoist",
            input.Reader,
            output.Writer,
            RpcSessionTestFixture.ClientOptions(runtimeContext),
            completeHandshake: false);
        RpcSessionTestFixture.CompleteHandshake(
            session,
            ProtocolV2Capabilities.FlowControl,
            streamReceiveWindowBytes: flowWindowBytes,
            connectionReceiveWindowBytes: flowWindowBytes);
        using var connectionCancellation = new CancellationTokenSource();
        await using var connection = new ClientConnection(
            owner,
            session,
            connectionCancellation,
            maxPendingCalls: 8,
            runtimeContext);

        var responseCodec = runtimeContext.Codecs.GetCodec<int>();
        _ = connection.PendingCalls.Rent(
            responseCodec,
            PendingCallKind.ClientStreaming,
            default,
            CancellationToken.None,
            out var requestId,
            hasResponsePayload: true,
            responseNullable: false);
        var producerToken = connection.PendingCalls.GetProducerCancellationToken(requestId);

        await session.AcquireStreamSendCreditAsync(
            requestId: 72,
            streamId: 0,
            encodedBytes: flowWindowBytes,
            cancellationToken: CancellationToken.None);

        var firstSizeAttempt = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var codec = new CountingExactSizedIntCodec(firstSizeAttempt);
        var send = connection.SendClientStreamAsync(
            requestId,
            0,
            Values(1, 2, 3),
            codec,
            producerToken);

        await firstSizeAttempt.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Ensure(codec.CanExactSizeReadCount == 1,
            "the exact-size client stream must read CanExactSize once before the item loop");
        Ensure(codec.TryGetEncodedSizeCount == 1,
            "the blocked first item must still compute its exact encoded size before waiting for credit");
        Ensure(codec.SerializeSizedCount == 0,
            "SerializeSized must not run while flow credit is exhausted");
        Ensure(!send.IsCompleted,
            "the exact-size client stream must remain blocked until flow credit is restored");
        Ensure(session.PreCreditSerializedByteLimit == 0,
            "the exact-size path must not instantiate the unsized pre-credit budget");

        session.ApplyWindowUpdate(72, new ProtocolV2WindowUpdate(0, flowWindowBytes));
        await send.WaitAsync(TimeSpan.FromSeconds(10));

        Ensure(codec.CanExactSizeReadCount == 1,
            "CanExactSize must stay hoisted across every item in the client stream");
        Ensure(codec.TryGetEncodedSizeCount == itemCount,
            "TryGetEncodedSize must still run once for every client stream item");
        Ensure(codec.SerializeSizedCount == itemCount,
            "SerializeSized must run once per item after credit admission");
    }

    [Test]
    public async Task ClientStreamTerminalShouldWaitForEnumeratorDisposal()
    {
        await VerifyDisposalBeforeTerminalAsync(fault: false, expire: false);
        await VerifyDisposalBeforeTerminalAsync(fault: true, expire: false);
        await VerifyDisposalBeforeTerminalAsync(fault: false, expire: true);
        await VerifyPublishedDisposalTerminalAsync(PendingCallCompletionReason.UserCancellation);
        await VerifyPublishedDisposalTerminalAsync(PendingCallCompletionReason.DeadlineExceeded);
        await VerifyPublishedDisposalTerminalAsync(PendingCallCompletionReason.ConnectionClosed);
    }

    [Test]
    public Task MissingInputAfterPublicationStopsSiblingsAndNotifiesThePeerOnce()
        => VerifyPublishedDisposalTerminalAsync(PendingCallCompletionReason.InvalidClientInput);

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    public Task DuplexProducerReentrantDisposalPreservesLocalAbortAndSendsOneCancel(
        bool expired, bool callerCanceled)
        => VerifyReentrantDuplexDisposalAsync(expired, callerCanceled, rejection: null);

    [Test]
    public Task GoAwayWinsBeforeProducerDisposesPublishedDuplexAndSendsNoCancel()
        => VerifyReentrantDuplexDisposalAsync(false, false,
            new SharpLinkException(SharpLinkErrorCode.Unavailable, "draining"));

    private static async Task VerifyReentrantDuplexDisposalAsync(
        bool expired, bool callerCanceled, SharpLinkException? rejection)
    {
        var clock = new ManualTimeProvider();
        await using var owner = ClientBuilderTestHelper.Build(
            new TestClientTransportFactory(), builder => builder.UseTimeProvider(clock));
        var context = (SharpLinkRuntimeContext)owner.RuntimeContext;
        var input = new Pipe();
        var output = new Pipe();
        await using var session = RpcSessionTestFixture.CreateSessionOverTestTransport(
            "reentrant-duplex-close", input.Reader, output.Writer, RpcSessionTestFixture.ClientOptions(context));
        using var connectionCancellation = new CancellationTokenSource();
        await using var connection = new ClientConnection(owner, session, connectionCancellation, 8, context);
        using var caller = new CancellationTokenSource();
        var table = connection.PendingCalls;
        var codec = context.Codecs.GetCodec<int>();
        var dispatcher = PooledAsyncStreamDispatcher<int>.Rent(default, codec);
        var registration = dispatcher.RetainForRegistration();
        var deadline = expired ? RpcDeadline.Create(TimeSpan.FromSeconds(1), clock) : default;
        var id = table.RegisterStream(PendingCallKind.DuplexStreaming, dispatcher, deadline, caller.Token);
        dispatcher.SetConsumerAbandonedCallback(connection.ConsumerAbandonedCallback, id);
        session.StreamManager.Register(id, 0, dispatcher);
        var admission = table.RetainInputProducer(id) ?? throw new InvalidOperationException("missing producer");
        Task? close = null;
        Task<bool>? move = null;
        try
        {
            PublishFixtureRequest(session, table, id, deadline, clock);
            await session.FlushSendQueueAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Ensure(table.TryStartInputProducer(id, admission), "producer must start after publication");
            var reader = dispatcher.GetAsyncEnumerator();
            move = reader.MoveNextAsync().AsTask();
            Ensure(!move.IsCompleted, "response reader must be suspended");

            // The first input closes the output synchronously when its sibling fails.
            // The pending slot is already empty when this callback runs.
            using var callback = admission.ProducerToken.Register(() => close = reader.DisposeAsync().AsTask());
            if (expired)
                clock.AdvanceWithoutRunningTimers(TimeSpan.FromSeconds(1));
            if (callerCanceled)
                caller.Cancel();
            if (rejection is not null)
                table.ApplyGoAway(0, rejection);
            var missing = await CaptureDisposalFailureAsync(
                connection.SendClientStreamAsync(id, 2, null!, codec, admission.ProducerToken));
            Ensure(missing is ArgumentNullException { ParamName: "stream" }, "sink must reject the missing input");
            await (close ?? throw new InvalidOperationException("producer callback did not run"))
                .WaitAsync(TimeSpan.FromSeconds(5));

            var frames = await FlushAndReadDisposalFramesAsync(session, output);
            Ensure(frames.Count == (rejection is null ? 2 : 1) && frames[0].Type == ProtocolV2FrameType.Request &&
                (rejection is not null || frames[1].Type == ProtocolV2FrameType.Cancel) &&
                frames.TrueForAll(frame => frame.RequestId == unchecked((ulong)id)),
                "only local failures should send exactly one Cancel");
            var terminal = await CaptureDisposalFailureAsync(move);
            Ensure(rejection is not null ? ReferenceEquals(terminal, rejection) :
                expired ? terminal is SharpLinkException { Code: SharpLinkErrorCode.DeadlineExceeded } :
                callerCanceled ? terminal is OperationCanceledException canceled && canceled.CancellationToken == caller.Token :
                ReferenceEquals(terminal, missing), "reentrant disposal must preserve the selected output failure");
            Ensure(!table.Contains(id) && session.StreamManager.ActiveStreamCount == 0 &&
                table.ActiveInputProducerCount == 1, "only the physical producer should remain");
        }
        finally
        {
            table.TryComplete(id, PendingCallCompletionReason.ConsumerAbandoned);
            await dispatcher.DisposeCapturedLeaseAsync(registration);
            table.ReleaseInputProducer(admission);
            dispatcher.ReleaseRegistrationRetention(registration);
            if (move is not null)
                _ = await CaptureDisposalFailureAsync(move);
            await output.Reader.CompleteAsync();
            await input.Writer.CompleteAsync();
        }
        Ensure(connection.ActiveCallCount == 0, "the writer must release its final ownership");
    }

    [Test]
    public async Task InterceptedMissingInputStillStopsSiblingsAndNotifiesThePeerOnce()
    {
        var registration = SharpLinkInterceptorRegistration.RequestMessages<int>(new IncrementInput().OnRequest);
        var chain = new RpcGeneratedUnaryInterceptors([registration.Stage]);
        var valid = chain.InterceptRequestMessages(Values(41), default, payloadNullable: false);
        await using (var reader = valid.GetAsyncEnumerator())
            Ensure(await reader.MoveNextAsync() && reader.Current == 42, "the exact item hook must match");

        // Older generated writers project all inputs before starting the first producer.
        var second = chain.InterceptRequestMessages<int>(null!, default, payloadNullable: false);
        await VerifyPublishedDisposalTerminalAsync(PendingCallCompletionReason.InvalidClientInput, second);
    }

    private sealed class IncrementInput
    {
        public int OnRequest(int request, SharpLinkUnaryCallContext context) => request + 1;
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FailedErrorNotificationPreservesTheProducerFaultAndRetiresCredit(bool cancelProducer)
    {
        var clock = new NotificationClock();
        await using var owner = ClientBuilderTestHelper.Build(
            new TestClientTransportFactory(), builder => builder.UseTimeProvider(clock));
        var runtime = (SharpLinkRuntimeContext)owner.RuntimeContext;
        var input = new Pipe();
        var output = new Pipe();
        await using var session = RpcSessionTestFixture.CreateSessionOverTestTransport(
            "producer-notification-failure", input.Reader, output.Writer,
            RpcSessionTestFixture.ClientOptions(runtime), completeHandshake: false);
        RpcSessionTestFixture.CompleteHandshake(session, ProtocolV2Capabilities.FlowControl,
            streamReceiveWindowBytes: 64, connectionReceiveWindowBytes: 64);
        using var connectionCancellation = new CancellationTokenSource();
        await using var connection = new ClientConnection(
            owner, session, connectionCancellation, maxPendingCalls: 8, runtime);
        var flow = ((RpcSessionProtocolState)typeof(RpcSession).GetField("_protocolState",
            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(session)!).FlowController!;
        var codec = runtime.Codecs.GetCodec<int>();
        var operation = connection.PendingCalls.Rent(codec, PendingCallKind.ClientStreaming,
            RpcDeadline.Create(TimeSpan.FromMinutes(1), clock), CancellationToken.None,
            out var requestId, hasResponsePayload: true, responseNullable: false);
        var outcome = operation.AsValueTask().AsTask();
        var producer = new GatedDisposalStream(emitItem: true);
        using var producerCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            connection.PendingCalls.GetProducerCancellationToken(requestId));
        var send = connection.SendClientStreamAsync(requestId, 1, producer, codec, producerCancellation.Token);
        try
        {
            await producer.DisposalEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var before = await FlushAndReadDisposalFramesAsync(session, output);
            Ensure(before.Count == 1 && before[0].Type == ProtocolV2FrameType.StreamData,
                "data must own actual flow credit before disposal fails");
            var waiter = flow.AcquireSendCreditAsync(requestId, 1, 64, CancellationToken.None).AsTask();
            Ensure(!waiter.IsCompleted, "a second sender must be waiting on the same stream");
            Exception error = cancelProducer
                ? new SharpLinkException(SharpLinkErrorCode.Unavailable, "original protocol failure")
                : new InvalidOperationException("original disposal failure");
            if (cancelProducer)
                producerCancellation.Cancel();
            else
                clock.Fail = true;
            producer.Release.SetException(error);
            var failure = await CaptureDisposalFailureAsync(send);
            clock.Fail = false;
            var rejection = await CaptureDisposalFailureAsync(waiter);
            Ensure(ReferenceEquals(failure, error) && clock.Failures == (cancelProducer ? 0 : 1) &&
                flow.ActiveSendStreamCount == 0 && flow.PendingSendCreditWaiterCount == 0,
                "notification failure must preserve disposal failure and retire the direction");
            Ensure(cancelProducer
                ? ReferenceEquals(rejection, error)
                : rejection is SharpLinkException { Code: SharpLinkErrorCode.Internal } &&
                    ReferenceEquals(rejection.InnerException, error),
                "same-stream credit waiters must receive the protocol failure even without a wire error");
            var after = await FlushAndReadDisposalFramesAsync(session, output);
            Ensure(after.Count == 0, "a failed notification cannot publish another terminal");
            session.ApplyWindowUpdate(requestId, new ProtocolV2WindowUpdate(1, checked((uint)(64 - flow.SendConnectionCredit))));
            Ensure(flow.SendConnectionCredit == 64 && flow.RetainedSendStreamCount == 0,
                "delivered credit must drain after notification failure");
        }
        finally
        {
            clock.Fail = false;
            producer.Release.TrySetResult();
            _ = await CaptureDisposalFailureAsync(send);
            connection.PendingCalls.TryComplete(requestId, PendingCallCompletionReason.ConsumerAbandoned);
            _ = await CaptureDisposalFailureAsync(outcome);
            await output.Reader.CompleteAsync();
            await input.Writer.CompleteAsync();
        }
    }

    private sealed class NotificationClock : TimeProvider
    {
        internal volatile bool Fail;
        internal int Failures;
        public override long GetTimestamp()
        {
            if (!Fail)
                return base.GetTimestamp();
            Interlocked.Increment(ref Failures);
            throw new InvalidOperationException("notification clock failure");
        }
    }

    private static async Task VerifyDisposalBeforeTerminalAsync(bool fault, bool expire)
    {
        var clock = new ManualTimeProvider();
        await using var owner = ClientBuilderTestHelper.Build(
            new TestClientTransportFactory(), builder => builder.UseTimeProvider(clock));
        var runtimeContext = (SharpLinkRuntimeContext)owner.RuntimeContext;
        var input = new Pipe();
        var output = new Pipe();
        await using var session = RpcSessionTestFixture.CreateSessionOverTestTransport(
            "client-stream-disposal-terminal",
            input.Reader, output.Writer, RpcSessionTestFixture.ClientOptions(runtimeContext));
        using var connectionCancellation = new CancellationTokenSource();
        await using var connection = new ClientConnection(
            owner, session, connectionCancellation, maxPendingCalls: 8, runtimeContext);

        var codec = runtimeContext.Codecs.GetCodec<int>();
        var deadline = expire ? RpcDeadline.Create(TimeSpan.FromSeconds(1), clock) : default;
        var operation = connection.PendingCalls.Rent(
            codec, PendingCallKind.ClientStreaming, deadline, CancellationToken.None,
            out var requestId, hasResponsePayload: true, responseNullable: false);
        var outcome = operation.AsValueTask().AsTask();
        var producer = new GatedDisposalStream();
        var send = connection.SendClientStreamAsync(
            requestId, 0, producer, codec, connection.PendingCalls.GetProducerCancellationToken(requestId));
        try
        {
            await producer.DisposalEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Ensure(!send.IsCompleted && producer.DisposeCalls == 1,
                "the producer must be physically suspended in exactly one DisposeAsync");

            // A real send-queue flush after DisposeAsync has entered establishes
            // the publication boundary without a sleep or a server-side race.
            var before = await FlushAndReadDisposalFramesAsync(session, output);
            Ensure(before.Count == 0,
                "no clean or error stream terminal may be published while disposal is pending");

            if (expire)
                clock.AdvanceWithoutRunningTimers(TimeSpan.FromSeconds(1));

            var expected = new InvalidOperationException("injected delayed producer disposal failure");
            if (fault)
                producer.Release.TrySetException(expected);
            else
                producer.Release.TrySetResult();

            Exception? failure = null;
            try { await send.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (Exception exception) { failure = exception; }

            var after = await FlushAndReadDisposalFramesAsync(session, output);
            Ensure(producer.DisposeCalls == 1, "producer disposal must not be repeated");
            if (expire)
            {
                Ensure(failure is SharpLinkException { Code: SharpLinkErrorCode.DeadlineExceeded },
                    "successful disposal crossing the frozen deadline must not publish success");
                Ensure(after.Count == 0, "deadline-owned producer must publish neither clean nor error EOF");
                var terminal = await CaptureSharpLinkExceptionAsync(outcome.WaitAsync(TimeSpan.FromSeconds(5)));
                Ensure(terminal.Code == SharpLinkErrorCode.DeadlineExceeded,
                    "the original pending call must own the deadline terminal");
            }
            else
            {
                Ensure(fault ? ReferenceEquals(failure, expected) : failure is null,
                    "the producer must preserve the disposal outcome");
                Ensure(after.Count == 1 && after[0].Type == ProtocolV2FrameType.StreamComplete &&
                    after[0].RequestId == unchecked((ulong)requestId) &&
                    (after[0].Flags & ProtocolV2FrameFlags.Error) ==
                        (fault ? ProtocolV2FrameFlags.Error : ProtocolV2FrameFlags.None),
                    "exactly one terminal with the disposal outcome must be published");
            }
        }
        finally
        {
            producer.Release.TrySetResult();
            // Drain even if the pre-release wire assertion fails on the old
            // product, so the negative control cannot strand a user callback.
            try { await send.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch { }
            connection.PendingCalls.TryComplete(requestId, PendingCallCompletionReason.ConsumerAbandoned);
            try { await outcome.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch { }
            await output.Reader.CompleteAsync();
            await input.Writer.CompleteAsync();
        }
    }

    // The peer is a controlled transport so that the actual Request, StreamData,
    // Cancel and absence of any late EOF can be inspected. The pending slot and
    // producer lease use the same publication/start/terminal APIs as real RPCs.
    private static async Task VerifyPublishedDisposalTerminalAsync(
        PendingCallCompletionReason reason, IAsyncEnumerable<int>? secondInput = null)
    {
        const int windowBytes = 64;
        const ushort streamId = 1;
        var timeout = TimeSpan.FromSeconds(5);
        var clock = new ManualTimeProvider();
        await using var owner = ClientBuilderTestHelper.Build(
            new TestClientTransportFactory(), builder => builder.UseTimeProvider(clock));
        var runtimeContext = (SharpLinkRuntimeContext)owner.RuntimeContext;
        var input = new Pipe();
        var output = new Pipe();
        await using var session = RpcSessionTestFixture.CreateSessionOverTestTransport(
            "published-client-stream-disposal-terminal",
            input.Reader, output.Writer, RpcSessionTestFixture.ClientOptions(runtimeContext),
            completeHandshake: false);
        RpcSessionTestFixture.CompleteHandshake(session, ProtocolV2Capabilities.FlowControl,
            streamReceiveWindowBytes: windowBytes, connectionReceiveWindowBytes: windowBytes);
        using var connectionCancellation = new CancellationTokenSource();
        await using var connection = new ClientConnection(
            owner, session, connectionCancellation, maxPendingCalls: 8, runtimeContext);
        using var caller = new CancellationTokenSource();
        var table = connection.PendingCalls;
        var codec = runtimeContext.Codecs.GetCodec<int>();
        var deadline = reason == PendingCallCompletionReason.DeadlineExceeded
            ? RpcDeadline.Create(TimeSpan.FromSeconds(1), clock) : default;
        var operation = table.Rent(codec, PendingCallKind.ClientStreaming, deadline, caller.Token,
            out var requestId, hasResponsePayload: true, responseNullable: false);
        var outcome = operation.AsValueTask().AsTask();
        var admission = table.RetainInputProducer(requestId)
            ?? throw new InvalidOperationException("missing input producer lease");
        var stateField = typeof(RpcSession).GetField("_protocolState", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("missing session protocol state");
        var flow = ((RpcSessionProtocolState)stateField.GetValue(session)!).FlowController
            ?? throw new InvalidOperationException("test session must negotiate flow control");
        var producer = new GatedDisposalStream(emitItem: true);
        Task? send = null;
        var released = false;
        try
        {
            PublishFixtureRequest(session, table, requestId, deadline, clock);
            Ensure(admission.RequestPublished && table.TryStartInputProducer(requestId, admission),
                "producer must own an actually published Request");
            send = connection.SendClientStreamAsync(requestId, streamId, producer, codec, admission.ProducerToken);
            await producer.DisposalEntered.Task.WaitAsync(timeout);
            Ensure(!send.IsCompleted && producer.DisposeCalls == 1,
                "published producer must suspend in disposal");
            var before = await FlushAndReadDisposalFramesAsync(session, output);
            Ensure(before.Count == 2 && before[0].Type == ProtocolV2FrameType.Request &&
                before[1].Type == ProtocolV2FrameType.StreamData &&
                before.TrueForAll(frame => frame.RequestId == unchecked((ulong)requestId)),
                "the published Request and its actual data must precede any terminal");
            var debt = checked((int)(windowBytes - flow.SendConnectionCredit));
            Ensure(debt > 0 && flow.ActiveSendStreamCount == 1 && table.ActiveInputProducerCount == 1,
                "the suspended producer must own a real send-credit debt and producer lease");

            var closed = new SharpLinkException(SharpLinkErrorCode.ConnectionClosed, "injected connection closure");
            Exception? missing = null;
            if (reason == PendingCallCompletionReason.InvalidClientInput)
            {
                // A previously compiled writer can supply a missing second input while the
                // first one is still disposing. It cannot report Task.WhenAll's failure yet.
                missing = await CaptureDisposalFailureAsync(
                    connection.SendClientStreamAsync(requestId, 2, secondInput!, codec, admission.ProducerToken));
                Ensure(missing is ArgumentNullException { ParamName: "stream" } &&
                    admission.ProducerToken.IsCancellationRequested,
                    "the missing source must release siblings without waiting for the writer to join");
            }
            else if (reason == PendingCallCompletionReason.UserCancellation)
                await caller.CancelAsync();
            else if (reason == PendingCallCompletionReason.DeadlineExceeded)
            {
                clock.AdvanceWithoutRunningTimers(TimeSpan.FromSeconds(1));
                Ensure(table.TryComplete(requestId, reason), "absolute deadline must claim the published slot");
            }
            else
            {
                // Select the same logical terminal reason as a transport failure,
                // leaving this controlled output alive solely for the wire witness.
                Ensure(table.TryComplete(requestId, reason, closed), "connection closure must claim the published slot");
            }

            var terminal = await CaptureDisposalFailureAsync(outcome);
            Ensure(reason switch
            {
                PendingCallCompletionReason.UserCancellation => terminal is OperationCanceledException canceled &&
                    canceled.CancellationToken == caller.Token,
                PendingCallCompletionReason.DeadlineExceeded =>
                    terminal is SharpLinkException { Code: SharpLinkErrorCode.DeadlineExceeded },
                PendingCallCompletionReason.InvalidClientInput => ReferenceEquals(terminal, missing),
                _ => ReferenceEquals(terminal, closed)
            }, "the public operation must preserve the selected terminal");
            Ensure(!table.Contains(requestId) && admission.ProducerToken.IsCancellationRequested &&
                table.ActiveInputProducerCount == 1 && !send.IsCompleted,
                "logical terminal must cancel but not prematurely release the physical producer");
            var terminalFrames = await FlushAndReadDisposalFramesAsync(session, output);
            Ensure(reason == PendingCallCompletionReason.ConnectionClosed ? terminalFrames.Count == 0 :
                terminalFrames.Count == 1 && terminalFrames[0].Type == ProtocolV2FrameType.Cancel &&
                terminalFrames[0].RequestId == unchecked((ulong)requestId),
                "a published local abort must emit exactly one Cancel; closure emits none");

            var late = new InvalidOperationException("late disposal fault after published terminal");
            producer.Release.TrySetException(late);
            var producerFailure = await CaptureDisposalFailureAsync(send);
            Ensure(ReferenceEquals(producerFailure, late) && producer.DisposeCalls == 1,
                "late physical disposal fault must be consumed exactly once");
            Ensure(!table.TryComplete(requestId, PendingCallCompletionReason.SendFailure, late),
                "the producer supervisor cannot replace the original terminal");
            var after = await FlushAndReadDisposalFramesAsync(session, output);
            Ensure(after.Count == 0, "late disposal fault must not emit another clean or error EOF");
            Ensure(flow.ActiveSendStreamCount == 0, "late producer exit must close send-flow state");
            // Model the peer returning its already delivered bytes. An aborted
            // stream may already have refunded them; duplicate credit must be harmless.
            session.ApplyWindowUpdate(requestId, new ProtocolV2WindowUpdate(streamId, checked((uint)debt)));
            Ensure(flow.RetainedSendStreamCount == 0 && flow.SendConnectionCredit == windowBytes,
                "all send-flow state and connection credit must drain");
            table.ReleaseInputProducer(admission);
            released = true;
            Ensure(table.ActiveCount == 0 && table.ActiveInputProducerCount == 0 && connection.ActiveCallCount == 0,
                "no pending or producer ownership may remain after physical disposal");
        }
        finally
        {
            producer.Release.TrySetResult();
            if (send is not null)
                _ = await CaptureDisposalFailureAsync(send);
            table.TryComplete(requestId, PendingCallCompletionReason.ConsumerAbandoned);
            if (!released)
                table.ReleaseInputProducer(admission);
            _ = await CaptureDisposalFailureAsync(outcome);
            await output.Reader.CompleteAsync();
            await input.Writer.CompleteAsync();
        }
    }

    private static void PublishFixtureRequest(RpcSession session, PendingRequestTable table,
        long requestId, RpcDeadline deadline, TimeProvider clock)
    {
        var flags = ProtocolV2FrameFlags.Cancellable | ProtocolV2FrameFlags.HasReturn;
        if (deadline.HasValue)
            flags |= ProtocolV2FrameFlags.HasTimeBudget;
        var writer = session.RentFrameWriter();
        var ownsWriter = true;
        try
        {
            using (writer.BeginPacketScope(ProtocolV2FrameType.Request, flags, unchecked((ulong)requestId)))
            {
                // The controlled peer does not dispatch this request; use a
                // syntactically complete nonzero method route.
                var size = ProtocolV3Constants.RequestPrefixBytes + (deadline.HasValue ? sizeof(long) : 0);
                var prefix = writer.GetSpan(size);
                BinaryPrimitives.WriteUInt64LittleEndian(prefix, RpcRouteId.Pack(1, 1).RawValue);
                if (deadline.HasValue)
                    BinaryPrimitives.WriteInt64LittleEndian(prefix[ProtocolV3Constants.RequestPrefixBytes..],
                        deadline.GetRemaining(clock).Ticks);
                writer.Advance(size);
            }
            ownsWriter = false;
            var prepared = session.PrepareOutboundFrame(writer, CancellationToken.None);
            if (!table.TryPublishRequest(requestId, session, prepared, observeEmission: false,
                    CancellationToken.None, failureObserver: null, out _, out var rejection))
            {
                if (rejection is null)
                    session.RuntimeContext.Buffers.Return(prepared);
                throw rejection ?? new InvalidOperationException("controlled Request was not published");
            }
        }
        finally
        {
            if (ownsWriter)
                session.RuntimeContext.Buffers.Return(writer);
        }
    }

    private static async Task<Exception?> CaptureDisposalFailureAsync(Task task)
    {
        try
        {
            await task.WaitAsync(TimeSpan.FromSeconds(5));
            return null;
        }
        catch (Exception exception)
        {
            return exception;
        }
    }

    private static async Task<List<ProtocolV2FrameHeader>> FlushAndReadDisposalFramesAsync(
        RpcSession session, Pipe output, ProtocolV2CancelReason? cancelReason = null,
        Action<uint>? onCredit = null)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        const long marker = 999;
        // Drain already-enqueued frames before inserting the marker, even if
        // a future send-queue policy gives responses a different priority.
        await session.FlushSendQueueAsync(timeout.Token);
        await session.SendRpcErrorWithBackpressureAsync(
            marker, new SharpLinkException(SharpLinkErrorCode.Internal, "wire boundary"), timeout.Token);
        await session.FlushSendQueueAsync(timeout.Token);
        var frames = new List<ProtocolV2FrameHeader>();
        while (true)
        {
            var read = await output.Reader.ReadAsync(timeout.Token);
            var remaining = read.Buffer;
            try
            {
                while (ProtocolV2FrameParser.TryReadFrame(
                    ref remaining, session.RuntimeContext.Protocol, out var header, out var payload))
                {
                    if (header.Type == ProtocolV2FrameType.Cancel && cancelReason is { } reason)
                        Ensure(ProtocolV2PayloadCodec.ReadCancelReason(payload) == reason, "wrong cancellation reason");
                    if (header.Type == ProtocolV2FrameType.WindowUpdate)
                        onCredit?.Invoke(ProtocolV2PayloadCodec.ReadWindowUpdate(payload).Credit);
                    if (header.Type == ProtocolV2FrameType.Response && header.RequestId == marker)
                    {
                        Ensure(remaining.IsEmpty, "the flushed boundary marker must be the last frame");
                        return frames;
                    }
                    frames.Add(header);
                }
                Ensure(!read.IsCompleted, "the flushed wire boundary marker must be present");
            }
            finally
            {
                output.Reader.AdvanceTo(remaining.Start, remaining.End);
            }
        }
    }

    private sealed class GatedDisposalStream(bool emitItem = false) : IAsyncEnumerable<int>, IAsyncEnumerator<int>
    {
        private int _moves;
        internal readonly TaskCompletionSource DisposalEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int DisposeCalls;

        public int Current => 7;
        public IAsyncEnumerator<int> GetAsyncEnumerator(CancellationToken cancellationToken = default) => this;
        public ValueTask<bool> MoveNextAsync() => ValueTask.FromResult(emitItem && Interlocked.Increment(ref _moves) == 1);

        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref DisposeCalls);
            DisposalEntered.TrySetResult();
            return new ValueTask(Release.Task);
        }
    }

    private static ClientConnection GetOnlyReadyConnection(SharpLinkClient client)
    {
        var connections = (ClientConnection[])(typeof(SharpLinkClient).GetField(
                "_readyConnections",
                BindingFlags.Instance | BindingFlags.NonPublic)
            ?.GetValue(client) ?? throw new Exception("cannot find ready connection selection snapshot"));
        Ensure(connections.Length == 1, "expected exactly one ready connection");
        return connections[0];
    }

    private static async Task<SharpLinkException> CaptureSharpLinkExceptionAsync(Task operation)
    {
        try
        {
            await operation;
        }
        catch (SharpLinkException exception)
        {
            return exception;
        }
        throw new Exception("expected SharpLinkException");
    }

    private static async Task<SharpLinkException> CaptureSharpLinkExceptionAsync<T>(Task<T> operation)
    {
        try
        {
            _ = await operation;
        }
        catch (SharpLinkException exception)
        {
            return exception;
        }
        throw new Exception("expected SharpLinkException");
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new Exception(message);
    }

    private static async IAsyncEnumerable<int> Values(params int[] values)
    {
        foreach (var value in values)
        {
            yield return value;
            await Task.Yield();
        }
    }

    private sealed class CountingNonExactSizedIntCodec : IRpcCodec<int>, IRpcSizedCodec<int>
    {
        private int _canExactSizeReadCount;
        private int _tryGetEncodedSizeCount;
        private int _serializeCount;

        internal int CanExactSizeReadCount => Volatile.Read(ref _canExactSizeReadCount);
        internal int TryGetEncodedSizeCount => Volatile.Read(ref _tryGetEncodedSizeCount);
        internal int SerializeCount => Volatile.Read(ref _serializeCount);

        public bool CanExactSize
        {
            get
            {
                Interlocked.Increment(ref _canExactSizeReadCount);
                return false;
            }
        }

        public void Serialize(in int value, IBufferWriter<byte> buffer)
        {
            Interlocked.Increment(ref _serializeCount);
            var span = buffer.GetSpan(sizeof(int));
            BitConverter.TryWriteBytes(span, value);
            buffer.Advance(sizeof(int));
        }

        public int Deserialize(in ReadOnlySequence<byte> buffer)
            => BitConverter.ToInt32(buffer.FirstSpan);

        public bool TryGetEncodedSize(in int value, out int size)
        {
            Interlocked.Increment(ref _tryGetEncodedSizeCount);
            size = sizeof(int);
            return true;
        }

        public bool TryGetEncodedSize(
            in int value,
            out int size,
            out IRpcSizedCodecSnapshot? snapshot)
        {
            Interlocked.Increment(ref _tryGetEncodedSizeCount);
            size = sizeof(int);
            snapshot = null;
            return true;
        }

        public void SerializeSized(
            in int value,
            IBufferWriter<byte> buffer,
            int size,
            IRpcSizedCodecSnapshot? snapshot)
            => throw new InvalidOperationException("non-exact codec must not use SerializeSized");

        public void ReleaseSnapshot(IRpcSizedCodecSnapshot? snapshot)
            => throw new InvalidOperationException("non-exact codec must not release a snapshot");
    }

    private sealed class CountingExactSizedIntCodec(TaskCompletionSource firstSizeAttempt)
        : IRpcCodec<int>, IRpcSizedCodec<int>
    {
        private int _canExactSizeReadCount;
        private int _tryGetEncodedSizeCount;
        private int _serializeSizedCount;

        internal int CanExactSizeReadCount => Volatile.Read(ref _canExactSizeReadCount);
        internal int TryGetEncodedSizeCount => Volatile.Read(ref _tryGetEncodedSizeCount);
        internal int SerializeSizedCount => Volatile.Read(ref _serializeSizedCount);

        public bool CanExactSize
        {
            get
            {
                Interlocked.Increment(ref _canExactSizeReadCount);
                return true;
            }
        }

        public void Serialize(in int value, IBufferWriter<byte> buffer)
            => throw new InvalidOperationException("exact-size client stream must not use Serialize");

        public int Deserialize(in ReadOnlySequence<byte> buffer)
            => BitConverter.ToInt32(buffer.FirstSpan);

        public bool TryGetEncodedSize(in int value, out int size)
        {
            RecordSizeAttempt();
            size = sizeof(int);
            return true;
        }

        public bool TryGetEncodedSize(
            in int value,
            out int size,
            out IRpcSizedCodecSnapshot? snapshot)
        {
            RecordSizeAttempt();
            size = sizeof(int);
            snapshot = null;
            return true;
        }

        public void SerializeSized(
            in int value,
            IBufferWriter<byte> buffer,
            int size,
            IRpcSizedCodecSnapshot? snapshot)
        {
            Ensure(size == sizeof(int), "exact-size client codec must receive the predicted size");
            Ensure(snapshot is null, "test exact-size client codec must not receive a snapshot");
            Interlocked.Increment(ref _serializeSizedCount);
            var span = buffer.GetSpan(sizeof(int));
            BitConverter.TryWriteBytes(span, value);
            buffer.Advance(sizeof(int));
        }

        public void ReleaseSnapshot(IRpcSizedCodecSnapshot? snapshot)
            => Ensure(snapshot is null, "test exact-size client codec must not release a snapshot");

        private void RecordSizeAttempt()
        {
            if (Interlocked.Increment(ref _tryGetEncodedSizeCount) == 1)
                firstSizeAttempt.TrySetResult();
        }
    }

    private sealed class MoveNextProbeStream : IAsyncEnumerable<int>, IAsyncEnumerator<int>
    {
        internal int MoveNextCalls;

        public int Current => 7;

        public IAsyncEnumerator<int> GetAsyncEnumerator(CancellationToken cancellationToken = default)
            => this;

        public ValueTask<bool> MoveNextAsync()
        {
            MoveNextCalls++;
            return ValueTask.FromResult(false);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
