using System.Threading;
using SharpLink.Client;
using SharpLink.UnitTests.Runtime;
using static SharpLink.UnitTests.Client.SharpLinkClientRetryDeadlineSupport;
using static SharpLink.UnitTests.Client.SharpLinkClientRetrySharedSupport;

namespace SharpLink.UnitTests.Client;

public sealed class SharpLinkClientRetryDeadlineTests
{
    [Test]
    public async Task RetryDelayEndingAtTheSharedDeadlineShouldWaitForTerminalArbitration()
    {
        var provider = new ManualTimeProvider();
        var transport = new TestClientTransportFactory();
        var admission = new CountingAdmissionPolicy();
        var client = ClientBuilderTestHelper.BuildEndpoint(
            Endpoint("retry-deadline", 5001), transport, builder =>
            {
                builder.UseTimeProvider(provider);
                ConfigureRetry(builder, RetryOptions(2, TimeSpan.FromSeconds(5)));
                builder.UseEndpointAdmission(admission);
                builder.UseRequestTimeout(TimeSpan.FromSeconds(5));
            });
        try
        {
            await client.ConnectAsync();
            var prepared = await ClientInvokerTestHelper.PrepareAsync(client, transport);
            var invocation = ClientInvokerTestHelper.InvokeIdempotentUnaryAsync(client, prepared).AsTask();
            var request = await transport.Connection.WaitForSentPacket(ProtocolV2FrameType.Request);
            var createdBeforeFailure = provider.CreatedTimerCount;

            await InjectErrorAsync(transport, request, SharpLinkErrorCode.Unavailable);
            Ensure(SpinWait.SpinUntil(
                () => client.ActiveClientCallCount == 0 && admission.ReportCount == 1 &&
                    provider.CreatedTimerCount > createdBeforeFailure &&
                    provider.EarliestTimerTimestamp == TimeSpan.FromSeconds(5).Ticks,
                TimeSpan.FromSeconds(2)),
                "the first physical attempt must report and drain into an armed retry deadline");
            Ensure(!invocation.IsCompleted,
                "a future deadline must remain a contender rather than completing the retry wait early");
            Ensure(!await transport.Connection.TryWaitForSentPacket(
                ProtocolV2FrameType.Request, TimeSpan.FromMilliseconds(100)),
                "retry backoff must not publish a second request before its deadline");

            provider.Advance(TimeSpan.FromSeconds(5));
            var failure = await EnsureThrows<SharpLinkException>(invocation);

            Ensure(failure.Code == SharpLinkErrorCode.DeadlineExceeded && failure.Message == "Request deadline exceeded.",
                "the frozen deadline must terminate the retry wait at its boundary");
            Ensure(!await transport.Connection.TryWaitForSentPacket(
                ProtocolV2FrameType.Request, TimeSpan.FromMilliseconds(100)),
                "deadline completion must not publish a second request");
            Ensure(admission.AcquireCount == 1 && admission.ReportCount == 1 &&
                ((ISharpLinkClientDrainInspector)client).ActiveCallCount == 0,
                "deadline completion must release the complete logical invocation");
        }
        finally
        {
            await client.DisposeAsync();
        }

        Ensure(provider.ActiveTimerCount == 0,
            "client shutdown must release the shared scheduler and heartbeat timers");

        await VerifyEarlyPeerDeadlineAsync();
    }

    private static async Task VerifyEarlyPeerDeadlineAsync()
    {
        var transport = new TestClientTransportFactory();
        var policy = new SharpLinkClientRetryBehaviorSupport.RecordingRetryPolicy();
        await using var client = SharpLinkClientRetryBehaviorSupport.CreateRetryClient(
            transport, policy, maxAttempts: 3, requestTimeout: TimeSpan.FromMinutes(1));
        var hits = 0;
        client.TypedInterceptors.Add(SharpLinkInterceptorRegistration.Response<int>((value, context) =>
        {
            Ensure(context.DeadlineSink is null && context.GetRemainingDeadline() > TimeSpan.Zero,
                "the response hook must retain its deadline without a shared claim object");
            hits++;
            return value + 1;
        }));
        await client.ConnectAsync();
        var prepared = await ClientInvokerTestHelper.PrepareAsync(client, transport);

        // Exercise both the first attempt and the retry loop. The policy retries
        // every error it sees, so a peer deadline must stop before policy evaluation.
        var wait = TimeSpan.FromSeconds(5);
        foreach (var (retry, expire) in new[] { (false, true), (true, true), (true, false) })
        {
            var evaluations = policy.Count;
            var invocation = ClientInvokerTestHelper.InvokeIdempotentUnaryAsync(client, prepared).AsTask();
            var request = await transport.Connection.WaitForSentPacket(ProtocolV2FrameType.Request).WaitAsync(wait);
            if (retry)
            {
                await InjectErrorAsync(transport, request, SharpLinkErrorCode.Unavailable);
                request = await transport.Connection.WaitForSentPacket(ProtocolV2FrameType.Request).WaitAsync(wait);
            }
            if (expire)
            {
                await InjectErrorAsync(transport, request, SharpLinkErrorCode.DeadlineExceeded);
                var error = await EnsureThrows<SharpLinkException>(invocation.WaitAsync(wait));
                Ensure(error.Code == SharpLinkErrorCode.DeadlineExceeded && error.Message == "Request deadline exceeded." &&
                    hits == 0, "a peer deadline must win before local expiry without invoking the response hook");
            }
            else
            {
                await transport.Connection.InjectInt32ResponseAsync(unchecked((long)request.RequestId), 41);
                Ensure(await invocation.WaitAsync(wait) == 42 && hits == 1, "transform the recovered result once");
            }
            Ensure(policy.Count - evaluations == (retry ? 1 : 0), "only Unavailable may reach the retry policy");
        }
    }
}
