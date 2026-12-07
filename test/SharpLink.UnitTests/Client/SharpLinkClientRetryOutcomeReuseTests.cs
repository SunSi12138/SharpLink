using System.Reflection;
using SharpLink.Client;
using SharpLink.UnitTests.Runtime;
using static SharpLink.UnitTests.Client.SharpLinkClientRetrySharedSupport;

namespace SharpLink.UnitTests.Client;

public sealed class SharpLinkClientRetryOutcomeReuseTests
{
    [Test]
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
        var invocation = ClientInvokerTestHelper.InvokeIdempotentUnaryAsync(client, prepared).AsTask();
        var firstRequest = await transport.Connection.WaitForSentPacket(ProtocolV2FrameType.Request);
        provider.Advance(TimeSpan.FromSeconds(1));
        await InjectErrorAsync(transport, firstRequest, SharpLinkErrorCode.Unavailable);

        // Attempt two is rejected synchronously by admission. The next emitted request is attempt three.
        var thirdRequest = await transport.Connection.WaitForSentPacket(ProtocolV2FrameType.Request)
            .WaitAsync(TimeSpan.FromSeconds(5));
        await transport.Connection.InjectInt32ResponseAsync(unchecked((long)thirdRequest.RequestId));

        Ensure(await invocation == 0, "third attempt result");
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
        Ensure(admission.ReportCount == 2 &&
               admission.Reports[0] == (1L, SharpLinkEndpointOutcomeKind.RemoteError) &&
               admission.Reports[1] == (3L, SharpLinkEndpointOutcomeKind.Success),
            "only the admitted attempts report, with their original tokens and terminal outcomes");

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
        client.UpdateEndpointAdmissionPolicy(admission);
        await InjectErrorAsync(transport, first, SharpLinkErrorCode.Unavailable);

        var retried = await transport.Connection.WaitForSentPacket(ProtocolV2FrameType.Request)
            .WaitAsync(TimeSpan.FromSeconds(5));
        Ensure(ReferenceEquals(observer, CaptureObserver(connection.PendingCalls)),
            "the retry must keep the same logical outcome when admission is installed");
        var replacement = new PermitRejectPermitAdmissionPolicy(throwOnReport: true);
        client.UpdateEndpointAdmissionPolicy(replacement);
        await transport.Connection.InjectInt32ResponseAsync(unchecked((long)retried.RequestId));
        Ensure(await invocation.WaitAsync(TimeSpan.FromSeconds(5)) == 0, "retry result");
        Ensure(admission.AcquireCount == 1 && admission.ReportCount == 1 &&
               admission.LastToken == 1 && admission.LastKind == SharpLinkEndpointOutcomeKind.Success,
            "the in-flight grant must report its original token and outcome exactly once to the issuing policy");
        Ensure(replacement.AcquireCount == 0 && replacement.ReportCount == 0,
            "replacing the policy must not redirect an in-flight report");
        client.DisableEndpointAdmissionPolicy();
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
        Ensure(admission.AcquireCount == 1 && admission.ReportCount == 1 &&
               replacement.AcquireCount == 0 && replacement.ReportCount == 0,
            "observer reuse without a lease must not report to either policy");

        client.UpdateEndpointAdmissionPolicy(replacement);
        using var cancellation = new CancellationTokenSource();
        var canceled = ClientInvokerTestHelper.InvokeIdempotentUnaryAsync(
            client, prepared, cancellationToken: cancellation.Token).AsTask();
        _ = await transport.Connection.WaitForSentPacket(ProtocolV2FrameType.Request)
            .WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        _ = await EnsureThrows<OperationCanceledException>(canceled.WaitAsync(TimeSpan.FromSeconds(5)));
        Ensure(replacement.AcquireCount == 1 && replacement.ReportCount == 1 &&
               replacement.LastToken == 1 && replacement.LastKind == SharpLinkEndpointOutcomeKind.Cancelled,
            "cancellation must consume a granted lease once without surfacing a throwing reporter");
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

    private sealed class PermitRejectPermitAdmissionPolicy(bool throwOnReport = false) : ISharpLinkEndpointAdmissionPolicy
    {
        public int AcquireCount { get; private set; }
        public int ReportCount { get; private set; }
        public List<(long Token, SharpLinkEndpointOutcomeKind Kind)> Reports { get; } = [];
        public long LastToken => Reports[^1].Token;
        public SharpLinkEndpointOutcomeKind LastKind => Reports[^1].Kind;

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
            Reports.Add((token, outcome.Kind));
            if (throwOnReport)
                throw new InvalidOperationException("Injected admission report failure.");
        }
    }
}
