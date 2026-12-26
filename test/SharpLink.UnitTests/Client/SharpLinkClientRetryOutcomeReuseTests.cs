using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Reflection;
using SharpLink.Client;
using SharpLink.UnitTests.Runtime;
using static SharpLink.UnitTests.Client.SharpLinkClientRetrySharedSupport;

namespace SharpLink.UnitTests.Client;

public sealed class SharpLinkClientRetryOutcomeReuseTests
{
    [Test]
    [NotInParallel]
    public async Task ReusedOutcomeShouldResetPerAttemptRetryContext()
    {
        var provider = new ManualTimeProvider();
        var transport = new TestClientTransportFactory();
        var retryPolicy = new RecordingSequenceRetryPolicy();
        var admission = new PermitRejectPermitAdmissionPolicy();
        await using var client = ClientBuilderTestHelper.BuildEndpoint(
            Endpoint("retry-outcome-reuse", 5001),
            transport,
            builder =>
            {
                builder.UseTimeProvider(provider);
                ConfigureRetry(builder, RetryOptions(3, TimeSpan.Zero));
                builder.UseRetry(retryPolicy);
                builder.UseEndpointAdmission(admission);
            });
        await client.ConnectAsync();

        var prepared = await ClientInvokerTestHelper.PrepareAsync(client, transport);
        const string attemptInstrument = "sharplink.client.attempts";
        const string retryInstrument = "sharplink.client.retries";
        long attempts = 0;
        long retries = 0;
        using var meter = new MeterListener
        {
            InstrumentPublished = static (instrument, owner) =>
            {
                if (ReferenceEquals(instrument.Meter, SharpLinkTelemetry.Meter) &&
                    instrument.Name is attemptInstrument or retryInstrument)
                    owner.EnableMeasurementEvents(instrument);
            }
        };
        meter.SetMeasurementEventCallback<long>((instrument, value, _, _) =>
        {
            if (instrument.Name == attemptInstrument)
                Interlocked.Add(ref attempts, value);
            else if (instrument.Name == retryInstrument)
                Interlocked.Add(ref retries, value);
        });
        meter.Start();

        var invocation = ClientInvokerTestHelper.InvokeIdempotentUnaryAsync(client, prepared).AsTask();
        var firstRequest = await transport.Connection.WaitForSentPacket(ProtocolV2FrameType.Request);
        Ensure(Volatile.Read(ref attempts) == 1 && Volatile.Read(ref retries) == 0,
            "first Request has one recorded attempt and no retry decision");
        provider.Advance(TimeSpan.FromSeconds(1));
        await InjectErrorAsync(transport, firstRequest, SharpLinkErrorCode.Unavailable);

        // Attempt two is rejected synchronously by admission. The next emitted request is attempt three.
        var thirdRequest = await transport.Connection.WaitForSentPacket(ProtocolV2FrameType.Request)
            .WaitAsync(TimeSpan.FromSeconds(5));
        await transport.Connection.InjectInt32ResponseAsync(unchecked((long)thirdRequest.RequestId));

        Ensure(await invocation == 0, "third attempt result");
        var observedAttempts = Volatile.Read(ref attempts);
        var observedRetries = Volatile.Read(ref retries);
        Ensure(firstRequest.RequestId != thirdRequest.RequestId && observedAttempts == 3 && observedRetries == 2,
            $"two admitted Requests had three recorded attempts and two retry decisions; actual {observedAttempts}/{observedRetries}");
        Ensure(retryPolicy.Contexts.Count == 2, "retry policy should observe the two failed attempts");
        Ensure(retryPolicy.Contexts[0].Attempt == 1, "first retry context attempt number");
        Ensure(retryPolicy.Contexts[0].ResponseObserved, "first remote error must be response-observed");
        Ensure(retryPolicy.Contexts[0].Elapsed == TimeSpan.FromSeconds(1), "first attempt elapsed time");
        Ensure(retryPolicy.Contexts[1].Attempt == 2, "second retry context attempt number");
        Ensure(!retryPolicy.Contexts[1].ResponseObserved,
            "synchronous admission rejection must not inherit response observation from attempt one");
        Ensure(retryPolicy.Contexts[1].Elapsed == TimeSpan.Zero,
            "attempt two elapsed time must restart when the outcome state is reused");
        Ensure(admission.AcquireCount == 3, "admission should evaluate all three attempts");
        Ensure(admission.ReportCount == 2, "only the two admitted attempts should report outcomes");

        await VerifyPooledOutcomeWithPolicyUpdateAsync();
    }

    private static async Task VerifyPooledOutcomeWithPolicyUpdateAsync()
    {
        var transport = new TestClientTransportFactory();
        var retry = new RecordingSequenceRetryPolicy();
        var admission = new PermitRejectPermitAdmissionPolicy();
        await using var client = ClientBuilderTestHelper.BuildEndpoint(
            Endpoint("retry-pooled-outcome", 5001), transport, builder =>
            {
                ConfigureRetry(builder, RetryOptions(2, TimeSpan.Zero));
                builder.UseRetry(retry);
            });
        await client.ConnectAsync();
        var prepared = await ClientInvokerTestHelper.PrepareAsync(client, transport);
        var connections = client.GetVersionConnections();
        Ensure(connections.Count == 1, "one prepared connection");
        Ensure(connections[0].TryGetConnection(out var connection),
            "prepared connection must be ready");

        // A failure before pending registration must return the untransferred reservation.
        var rent = typeof(SharpLinkClient).GetMethod("RentRetryAttemptOutcome", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var unregistered = rent.Invoke(client, [default(RpcMethodDescriptor)])!;
        unregistered.GetType().GetMethod("Release")!.Invoke(unregistered, null);

        var invocation = ClientInvokerTestHelper.InvokeIdempotentUnaryAsync(client, prepared).AsTask();
        var first = await transport.Connection.WaitForSentPacket(ProtocolV2FrameType.Request)
            .WaitAsync(TimeSpan.FromSeconds(5));
        var observer = CaptureObserver(connection.PendingCalls);
        Ensure(ReferenceEquals(unregistered, observer),
            "returning a logical call before registration must release the reserved pending reference");
        client.TryUpdateEndpointAdmissionPolicy(admission).RequirePublished();
        await InjectErrorAsync(transport, first, SharpLinkErrorCode.Unavailable);

        var retried = await transport.Connection.WaitForSentPacket(ProtocolV2FrameType.Request)
            .WaitAsync(TimeSpan.FromSeconds(5));
        Ensure(ReferenceEquals(observer, CaptureObserver(connection.PendingCalls)),
            "the retry must keep the same logical outcome when admission is installed");
        client.TryDisableEndpointAdmissionPolicy().RequirePublished();
        await transport.Connection.InjectInt32ResponseAsync(unchecked((long)retried.RequestId));
        Ensure(await invocation.WaitAsync(TimeSpan.FromSeconds(5)) == 0, "retry result");
        Ensure(admission.AcquireCount == 1 && admission.ReportCount == 1,
            "the in-flight admission grant must report to the policy that issued it");
        Ensure(retry.Contexts.Count == 1 && retry.Contexts[0].ResponseObserved,
            "the remote error must still publish the retry context");

        using var drain = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (connection.PendingCalls.ActiveCount != 0)
            await Task.Delay(1, drain.Token);

        var next = ClientInvokerTestHelper.InvokeIdempotentUnaryAsync(client, prepared).AsTask();
        var nextRequest = await transport.Connection.WaitForSentPacket(ProtocolV2FrameType.Request)
            .WaitAsync(TimeSpan.FromSeconds(5));
        Ensure(ReferenceEquals(observer, CaptureObserver(connection.PendingCalls)),
            "the next logical call must reuse the drained observer");
        await transport.Connection.InjectInt32ResponseAsync(unchecked((long)nextRequest.RequestId));
        Ensure(await next.WaitAsync(TimeSpan.FromSeconds(5)) == 0, "next call result");
        Ensure(admission.AcquireCount == 1 && admission.ReportCount == 1,
            "observer reuse must not carry a previous admission lease");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task BuiltinRetryShouldOnlyArmTheNonfinalAttempt(bool withAdmission)
    {
        var transport = new TestClientTransportFactory();
        var admission = new RecordingAdmission();
        await using var client = ClientBuilderTestHelper.BuildEndpoint(
            Endpoint("wire-retry", 5001), transport, builder =>
            {
                ConfigureRetry(builder, RetryOptions(2, TimeSpan.Zero));
                if (withAdmission)
                    builder.UseEndpointAdmission(admission);
            });
        await client.ConnectAsync();
        // A process-wide Activity listener must not turn on attempt spans for this test.
        client.UpdateTelemetryDetailPolicy(SharpLinkTelemetryDetailMode.Basic);
        var prepared = await ClientInvokerTestHelper.PrepareAsync(client, transport);
        Ensure(client.GetVersionConnections()[0].TryGetConnection(out var connection), "ready connection");
        var invocation = ClientInvokerTestHelper.InvokeIdempotentUnaryAsync(client, prepared).AsTask();
        var first = await transport.Connection.WaitForSentPacket(ProtocolV2FrameType.Request)
            .WaitAsync(TimeSpan.FromSeconds(5));
        var observer = (IBuiltinWireRetryObserver)CaptureObserver(connection.PendingCalls);
        Ensure(observer.WireRetryIsArmed && observer.RequiresRemoteException == withAdmission,
            "only admission needs a materialized nonfinal error");
        await InjectErrorAsync(transport, first, SharpLinkErrorCode.Unavailable);

        var final = await transport.Connection.WaitForSentPacket(ProtocolV2FrameType.Request)
            .WaitAsync(TimeSpan.FromSeconds(5));
        Ensure(first.RequestId != final.RequestId && ReferenceEquals(observer, CaptureObserver(connection.PendingCalls)) &&
            !observer.WireRetryIsArmed, "the final attempt must reset the reported retry marker");
        var payload = new ArrayBufferWriter<byte>();
        ProtocolV2PayloadCodec.WriteError(payload, SharpLinkErrorCode.Unavailable, 73, "last attempt", 128, out _);
        await transport.Connection.InjectFrameAsync(ProtocolV2FrameType.Response,
            ProtocolV2FrameFlags.Error, final.RequestId, payload.WrittenMemory);
        var error = await EnsureThrows<SharpLinkException>(invocation.WaitAsync(TimeSpan.FromSeconds(5)));
        Ensure(error is { Code: SharpLinkErrorCode.Unavailable, DetailCode: 73, Message: "last attempt" },
            "retry exhaustion must surface the final remote error");
        Ensure(admission.Reports.Count == (withAdmission ? 2 : 0), "one report per acquired lease");
        for (var i = 0; i < admission.Reports.Count; ++i)
        {
            var (outcome, token) = admission.Reports[i];
            Ensure(token == i + 1 && outcome.Kind == SharpLinkEndpointOutcomeKind.RemoteError &&
                outcome.ErrorCode == SharpLinkErrorCode.Unavailable && outcome.ResponseObserved,
                "each admission report must retain its token and observed remote status");
        }
    }

    [Test]
    public async Task UnavailableAtTheDeadlineShouldReportOnlyTheExpiredLease()
    {
        var clock = new ManualTimeProvider();
        var timeout = TimeSpan.FromSeconds(1);
        var transport = new TestClientTransportFactory();
        var admission = new RecordingAdmission();
        await using var client = ClientBuilderTestHelper.BuildEndpoint(
            Endpoint("expired-wire-retry", 5001), transport, builder =>
            {
                builder.UseTimeProvider(clock);
                builder.UseRequestTimeout(timeout);
                ConfigureRetry(builder, RetryOptions(2, TimeSpan.Zero));
                builder.UseEndpointAdmission(admission);
            });
        await client.ConnectAsync();
        var prepared = await ClientInvokerTestHelper.PrepareAsync(client, transport);
        var invocation = ClientInvokerTestHelper.InvokeIdempotentUnaryAsync(client, prepared).AsTask();
        var first = await transport.Connection.WaitForSentPacket(ProtocolV2FrameType.Request)
            .WaitAsync(TimeSpan.FromSeconds(5));
        clock.AdvanceWithoutRunningTimers(timeout);
        await InjectErrorAsync(transport, first, SharpLinkErrorCode.Unavailable);
        var error = await EnsureThrows<SharpLinkException>(invocation.WaitAsync(TimeSpan.FromSeconds(5)));
        Ensure(error.Code == SharpLinkErrorCode.DeadlineExceeded && admission.Reports.Count == 1,
            "the expired call must fail without retrying the remote error");
        var (outcome, token) = admission.Reports[0];
        Ensure(token == 1 && outcome.Kind == SharpLinkEndpointOutcomeKind.DeadlineExceeded &&
            outcome.ErrorCode == SharpLinkErrorCode.DeadlineExceeded && !outcome.ResponseObserved,
            "the admission lease must observe the winning deadline");
    }

    private sealed class RecordingAdmission : ISharpLinkEndpointAdmissionPolicy
    {
        private long _token;
        internal List<(SharpLinkEndpointOutcome Outcome, long Token)> Reports { get; } = [];

        public SharpLinkEndpointAdmissionDecision TryAcquire(
            in SharpLinkEndpointCandidate endpoint, in RpcMethodDescriptor method)
            => new(true, ++_token, null);

        public void Report(in SharpLinkEndpointOutcome outcome, long token) => Reports.Add((outcome, token));
    }

    [Test]
    [NotInParallel]
    public async Task SampledWireRetryShouldStopEachAttemptBeforeItsLogicalTerminal()
    {
        var transport = new TestClientTransportFactory(ProtocolV2Capabilities.CancellationReason);
        await using var client = ClientBuilderTestHelper.Build(transport, builder =>
        {
            ConfigureRetry(builder, RetryOptions(2, TimeSpan.Zero));
            builder.UseRequestTimeout();
        });
        await client.ConnectAsync();
        var prepared = await ClientInvokerTestHelper.PrepareAsync(client, transport);
        Ensure(client.GetVersionConnections()[0].TryGetConnection(out var connection), "prepared connection");
        using var parent = new Activity("retry-parent").SetIdFormat(ActivityIdFormat.W3C).Start();
        foreach (var sampling in new[]
                 {
                     ActivitySamplingResult.PropagationData, ActivitySamplingResult.AllData,
                     ActivitySamplingResult.AllDataAndRecorded
                 })
        {
            await VerifyAsync(sampling, exhausted: false, cancel: false);
            await VerifyAsync(sampling, exhausted: true, cancel: false);
            await VerifyAsync(sampling, exhausted: false, cancel: true);
        }

        async Task VerifyAsync(ActivitySamplingResult sampling, bool exhausted, bool cancel)
        {
            var stopped = new List<Activity>();
            using var cancellation = new CancellationTokenSource();
            using var listener = new ActivityListener
            {
                ShouldListenTo = static source => ReferenceEquals(source, SharpLinkTelemetry.ClientActivitySource),
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => sampling,
                SampleUsingParentId = (ref ActivityCreationOptions<string> _) => sampling,
                ActivityStarted = activity =>
                {
                    if (exhausted && activity.IsAllDataRequested)
                        activity.SetTag("rpc.system", "listener-placeholder");
                },
                ActivityStopped = activity =>
                {
                    stopped.Add(activity);
                    if (cancel && stopped.Count == 1)
                        cancellation.Cancel();
                }
            };
            ActivitySource.AddActivityListener(listener);
            using var upgrade = sampling == ActivitySamplingResult.PropagationData && cancel
                ? new ActivityListener
                {
                    ShouldListenTo = static source => ReferenceEquals(source, SharpLinkTelemetry.ClientActivitySource),
                    Sample = static (ref ActivityCreationOptions<ActivityContext> options) =>
                        options.Name == "sharplink.rpc.attempt" ? ActivitySamplingResult.AllData : ActivitySamplingResult.None,
                    SampleUsingParentId = static (ref ActivityCreationOptions<string> options) =>
                        options.Name == "sharplink.rpc.attempt" ? ActivitySamplingResult.AllData : ActivitySamplingResult.None
                }
                : null;
            if (upgrade is not null)
                ActivitySource.AddActivityListener(upgrade);

            var pending = ClientInvokerTestHelper.InvokeIdempotentUnaryAsync(client, prepared,
                cancellationToken: cancellation.Token).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Ensure(ReferenceEquals(Activity.Current, parent), "launch restores the caller activity");
            var first = await transport.Connection.WaitForSentPacket(ProtocolV2FrameType.Request)
                .WaitAsync(TimeSpan.FromSeconds(5));
            Ensure(CaptureObserver(connection.PendingCalls) is IBuiltinWireRetryObserver
                { WireRetryIsArmed: true, RequiresRemoteException: false }, "sampled intermediate wire error can be reported directly");
            await InjectErrorAsync(transport, first, SharpLinkErrorCode.Unavailable);
            if (cancel)
            {
                var error = await EnsureThrows<OperationCanceledException>(pending);
                Ensure(error.CancellationToken == cancellation.Token, "listener cancellation preserves the caller token");
            }
            else
            {
                var second = await transport.Connection.WaitForSentPacket(ProtocolV2FrameType.Request)
                    .WaitAsync(TimeSpan.FromSeconds(5));
                Ensure(CaptureObserver(connection.PendingCalls) is IBuiltinWireRetryObserver { WireRetryIsArmed: false },
                    "the final error must reach the caller");
                if (exhausted)
                {
                    await InjectErrorAsync(transport, second, SharpLinkErrorCode.Unavailable);
                    var error = await EnsureThrows<SharpLinkException>(pending);
                    Ensure(error.Code == SharpLinkErrorCode.Unavailable && error.Message == nameof(SharpLinkErrorCode.Unavailable),
                        "the terminal remote exception retains its code and message");
                }
                else
                {
                    await transport.Connection.InjectInt32ResponseAsync(unchecked((long)second.RequestId), 73);
                    Ensure(await pending == 73, "recovered response");
                }
            }

            Ensure(ReferenceEquals(Activity.Current, parent) && stopped.Count == (cancel ? 2 : 3),
                "the caller activity survives one stop per attempt and one logical stop");
            // A second listener can upgrade either span independently.
            foreach (var span in stopped)
            {
                if (sampling != ActivitySamplingResult.PropagationData ||
                    (upgrade is not null && span.OperationName == "sharplink.rpc.attempt"))
                    Ensure(span.IsAllDataRequested, "a full sampling request must enable full data");
                CheckIdentityTags(span);
            }
            var logical = stopped[^1];
            Ensure(logical.OperationName == "sharplink.rpc" && ReferenceEquals(logical.Parent, parent) &&
                logical.Status == (cancel || exhausted ? ActivityStatusCode.Error : ActivityStatusCode.Ok) &&
                logical.StatusDescription == (cancel ? "Cancelled" : exhausted ? "Unavailable" : null),
                "logical status reflects only the final outcome");
            for (var i = 0; i < stopped.Count - 1; i++)
            {
                var attempt = stopped[i];
                var failed = i == 0 || exhausted;
                Ensure(attempt.OperationName == "sharplink.rpc.attempt" && ReferenceEquals(attempt.Parent, logical) &&
                    attempt.TraceId == parent.TraceId && attempt.ParentSpanId == logical.SpanId,
                    "the attempts share their logical W3C parent");
                Ensure(attempt.Status == (failed ? ActivityStatusCode.Error : ActivityStatusCode.Ok) &&
                    attempt.StatusDescription == (failed ? "Unavailable" : null) &&
                    Equals(attempt.GetTagItem("error.type"), failed ? typeof(SharpLinkException).FullName : null),
                    "propagation and full sampling preserve attempt errors");
                Ensure(Equals(attempt.GetTagItem("rpc.sharplink.attempt"),
                    attempt.IsAllDataRequested ? (object)(i + 1) : null),
                    "only full sampling records attempt numbers");
            }
        }
    }

    [Test]
    [NotInParallel]
    public async Task ArmedSampledRetryMustPreserveNonRetryableRemoteDetails()
    {
        var transport = new TestClientTransportFactory();
        var admission = new RecordingAdmission();
        await using var client = ClientBuilderTestHelper.BuildEndpoint(
            Endpoint("wire-retry-detail", 5001), transport, builder =>
            {
                ConfigureRetry(builder, RetryOptions(2, TimeSpan.Zero));
                builder.UseEndpointAdmission(admission);
            });
        await client.ConnectAsync();
        var prepared = await ClientInvokerTestHelper.PrepareAsync(client, transport);
        Ensure(client.GetVersionConnections()[0].TryGetConnection(out var connection), "prepared connection");
        var stopped = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = static source => ReferenceEquals(source, SharpLinkTelemetry.ClientActivitySource),
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.PropagationData,
            SampleUsingParentId = static (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.PropagationData,
            ActivityStopped = stopped.Add
        };
        ActivitySource.AddActivityListener(listener);

        var pending = ClientInvokerTestHelper.InvokeIdempotentUnaryAsync(client, prepared).AsTask();
        var request = await transport.Connection.WaitForSentPacket(ProtocolV2FrameType.Request)
            .WaitAsync(TimeSpan.FromSeconds(5));
        Ensure(CaptureObserver(connection.PendingCalls) is IBuiltinWireRetryObserver
            { WireRetryIsArmed: true, RequiresRemoteException: true }, "the admission lease requires a real error");
        const string message = "queue exhausted λ";
        const ushort detail = SharpLinkErrorDetails.ResourceExhausted.AdmissionQueue;
        var payload = new ArrayBufferWriter<byte>();
        ProtocolV2PayloadCodec.WriteError(payload, SharpLinkErrorCode.ResourceExhausted, detail, message, 128, out _);
        await transport.Connection.InjectFrameAsync(ProtocolV2FrameType.Response, ProtocolV2FrameFlags.Error,
            request.RequestId, payload.WrittenMemory);

        var error = await EnsureThrows<SharpLinkException>(pending.WaitAsync(TimeSpan.FromSeconds(5)));
        Ensure(error is { Code: SharpLinkErrorCode.ResourceExhausted, DetailCode: detail, Message: message },
            "an armed retry must preserve a different remote code, detail and message");
        Ensure(admission.Reports.Count == 1 && admission.Reports[0].Outcome is
            { Kind: SharpLinkEndpointOutcomeKind.RemoteError, ErrorCode: SharpLinkErrorCode.ResourceExhausted, ResponseObserved: true },
            "the single lease observes the original remote failure");
        Ensure(stopped.Count == 2 && stopped[0].OperationName == "sharplink.rpc.attempt" &&
            stopped[1].OperationName == "sharplink.rpc" && ReferenceEquals(stopped[0].Parent, stopped[1]) &&
            stopped.All(span => span.Status == ActivityStatusCode.Error &&
                span.StatusDescription == nameof(SharpLinkErrorCode.ResourceExhausted) &&
                Equals(span.GetTagItem("error.type"), typeof(SharpLinkException).FullName)) &&
            Equals(stopped[1].GetTagItem("rpc.sharplink.resource_exhaustion_reason"), SharpLinkResourceExhaustion.AdmissionQueue),
            "sampling must preserve both error statuses and the logical resource reason");
        foreach (var span in stopped)
            CheckIdentityTags(span);
    }

    private static void CheckIdentityTags(Activity span)
    {
        var full = span.IsAllDataRequested;
        Ensure(Equals(span.GetTagItem("rpc.system"), full ? "sharplink" : null) &&
            span.TagObjects.Count(pair => pair.Key == "rpc.system") == (full ? 1 : 0),
            "identity tags must respect sampling and replace earlier listener values");
    }

    [Test]
    [NotInParallel]
    public async Task DeadlineClaimedDuringAdmissionReportMustPreserveFailedWireAttempt()
    {
        var transport = new TestClientTransportFactory();
        var admission = new DeadlineClaimingAdmission();
        await using var client = ClientBuilderTestHelper.BuildEndpoint(
            Endpoint("wire-retry-deadline", 5001), transport, builder =>
            {
                ConfigureRetry(builder, RetryOptions(2, TimeSpan.Zero));
                builder.UseRequestTimeout();
                builder.AddInterceptor(admission);
                builder.UseEndpointAdmission(admission);
            });
        await client.ConnectAsync();
        var prepared = await ClientInvokerTestHelper.PrepareAsync(client, transport);
        Ensure(client.GetVersionConnections()[0].TryGetConnection(out var connection), "prepared connection");
        var stopped = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = static source => ReferenceEquals(source, SharpLinkTelemetry.ClientActivitySource),
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            SampleUsingParentId = static (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.AllData,
            ActivityStopped = stopped.Add
        };
        ActivitySource.AddActivityListener(listener);

        var pending = ClientInvokerTestHelper.InvokeIdempotentUnaryAsync(client, prepared).AsTask();
        var request = await transport.Connection.WaitForSentPacket(ProtocolV2FrameType.Request)
            .WaitAsync(TimeSpan.FromSeconds(5));
        Ensure(CaptureObserver(connection.PendingCalls) is IBuiltinWireRetryObserver
            { WireRetryIsArmed: true, RequiresRemoteException: true }, "the admitted attempt must use the wire retry path");
        await InjectErrorAsync(transport, request, SharpLinkErrorCode.Unavailable);
        var error = await EnsureThrows<SharpLinkException>(pending.WaitAsync(TimeSpan.FromSeconds(5)));
        Ensure(error.Code == SharpLinkErrorCode.DeadlineExceeded && admission.Claimed &&
            admission.Acquisitions == 1 && admission.Reports == 1,
            "the shared deadline ends the logical call before a second admission");
        Ensure(stopped.Count == 2 && stopped[0].OperationName == "sharplink.rpc.attempt" &&
            stopped[0].StatusDescription == nameof(SharpLinkErrorCode.Unavailable) &&
            stopped[1].OperationName == "sharplink.rpc" &&
            stopped[1].StatusDescription == nameof(SharpLinkErrorCode.DeadlineExceeded) &&
            stopped.All(span => span.IsAllDataRequested && span.Status == ActivityStatusCode.Error &&
                Equals(span.GetTagItem("error.type"), typeof(SharpLinkException).FullName)),
            "the claimed remote failure must stop before the later logical deadline");
    }

    private sealed class DeadlineClaimingAdmission : ISharpLinkClientInterceptor, ISharpLinkEndpointAdmissionPolicy
    {
        private SharpLinkClient.ClientLogicalCallState? _logical;
        internal bool Claimed { get; private set; }
        internal int Acquisitions { get; private set; }
        internal int Reports { get; private set; }

        public ValueTask<SharpLinkClientInvocationResult> InvokeAsync(
            SharpLinkClientInvocationContext context, SharpLinkClientInvocationDelegate next)
        {
            // Use the actual shared deadline flag. A custom clock would disable wire deferral.
            var state = context.InterceptorPipelineState!;
            _logical = (SharpLinkClient.ClientLogicalCallState)state.GetType().BaseType!
                .GetProperty("LogicalCall", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(state)!;
            return next(context);
        }

        public SharpLinkEndpointAdmissionDecision TryAcquire(
            in SharpLinkEndpointCandidate endpoint, in RpcMethodDescriptor method)
            => new(true, ++Acquisitions, null);

        public void Report(in SharpLinkEndpointOutcome outcome, long token)
        {
            Reports++;
            Claimed = token == 1 && outcome.Kind == SharpLinkEndpointOutcomeKind.RemoteError &&
                outcome.ErrorCode == SharpLinkErrorCode.Unavailable && outcome.ResponseObserved &&
                _logical!.TryClaimDeadline();
        }
    }

    private static object CaptureObserver(PendingRequestTable table)
    {
        var pending = PendingRequestTableTestFixture.CaptureSinglePendingCall(table);
        return pending.GetType().GetProperty("CompletionObserver", BindingFlags.Public | BindingFlags.Instance)!
            .GetValue(pending)!;
    }

    private sealed class RecordingSequenceRetryPolicy : ISharpLinkRetryPolicy
    {
        public List<SharpLinkRetryContext> Contexts { get; } = [];

        public SharpLinkRetryDecision Evaluate(in SharpLinkRetryContext context)
        {
            Contexts.Add(context);
            return new SharpLinkRetryDecision(true, TimeSpan.Zero);
        }
    }

    private sealed class PermitRejectPermitAdmissionPolicy : ISharpLinkEndpointAdmissionPolicy
    {
        public int AcquireCount { get; private set; }
        public int ReportCount { get; private set; }

        public SharpLinkEndpointAdmissionDecision TryAcquire(
            in SharpLinkEndpointCandidate endpoint,
            in RpcMethodDescriptor method)
        {
            AcquireCount++;
            return AcquireCount == 2
                ? new SharpLinkEndpointAdmissionDecision(false, Token: 0, RetryAfter: null)
                : new SharpLinkEndpointAdmissionDecision(true, Token: AcquireCount, RetryAfter: null);
        }

        public void Report(in SharpLinkEndpointOutcome outcome, long token)
        {
            ReportCount++;
            Ensure(token is 1 or 3, "admission report token must belong to an admitted attempt");
        }
    }
}
