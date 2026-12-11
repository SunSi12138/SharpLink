using System.Diagnostics.Metrics;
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
