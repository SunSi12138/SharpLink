using SharpLink.Client;
using SharpLink.Sdk;
using SharpLink.UnitTests.Runtime;
using static SharpLink.UnitTests.Client.SharpLinkClientRetrySharedSupport;

namespace SharpLink.UnitTests.Client;

public sealed class SharpLinkClientRuntimeEndpointAdmissionTests
{
    [Test]
    public async Task ReplacedPolicyMustNotReceiveAnOlderAttemptsReport()
    {
        var transport = new TestClientTransportFactory();
        var first = new RecordingAdmissionPolicy(token: 11);
        var second = new RecordingAdmissionPolicy(token: 22);
        await using var client = ClientBuilderTestHelper.BuildEndpoint(
            Endpoint("runtime-admission", 5001),
            transport,
            builder => builder.UseEndpointAdmission(first));
        await client.ConnectAsync();

        var prepared = await ClientInvokerTestHelper.PrepareAsync(client, transport);
        var firstInvocation = ClientInvokerTestHelper.InvokeUnaryAsync(client, prepared).AsTask();
        var firstRequest = await transport.Connection.WaitForSentPacket(ProtocolV2FrameType.Request);
        Ensure(first.AcquireCount == 1, "the initial policy must acquire the first attempt");

        client.TryUpdateEndpointAdmissionPolicy(second).RequirePublished();
        var updated = client.GetEndpointAdmissionPolicySnapshot();
        Ensure(updated.Generation == 1 && updated.Kind == SharpLinkEndpointAdmissionPolicyKind.Custom,
            "replacement must publish one custom admission generation");

        await transport.Connection.InjectInt32ResponseAsync(unchecked((long)firstRequest.RequestId));
        Ensure(await firstInvocation == 0, "first invocation result");
        Ensure(first.ReportCount == 1 && first.LastReportedToken == 11,
            "the old attempt must report to the exact policy/token that admitted it");
        Ensure(second.ReportCount == 0,
            "the replacement policy must not receive the old attempt report");

        var secondInvocation = ClientInvokerTestHelper.InvokeUnaryAsync(client, prepared).AsTask();
        var secondRequest = await transport.Connection.WaitForSentPacket(ProtocolV2FrameType.Request);
        Ensure(second.AcquireCount == 1, "the next attempt must use the replacement policy");
        await transport.Connection.InjectInt32ResponseAsync(unchecked((long)secondRequest.RequestId));
        Ensure(await secondInvocation == 0, "second invocation result");
        Ensure(second.ReportCount == 1 && second.LastReportedToken == 22,
            "the replacement policy must own its own attempt report");
    }

    [Test]
    public async Task DisableMustBypassFutureAttemptsWithoutDroppingAnExistingLease()
    {
        var transport = new TestClientTransportFactory();
        var policy = new RecordingAdmissionPolicy(token: 31);
        await using var client = ClientBuilderTestHelper.BuildEndpoint(
            Endpoint("runtime-admission-disable", 5002),
            transport,
            builder => builder.UseEndpointAdmission(policy));
        await client.ConnectAsync();

        var prepared = await ClientInvokerTestHelper.PrepareAsync(client, transport);
        var oldInvocation = ClientInvokerTestHelper.InvokeUnaryAsync(client, prepared).AsTask();
        var oldRequest = await transport.Connection.WaitForSentPacket(ProtocolV2FrameType.Request);
        client.TryDisableEndpointAdmissionPolicy().RequirePublished();
        var disabled = client.GetEndpointAdmissionPolicySnapshot();
        Ensure(disabled.Generation == 1 && disabled.Kind == SharpLinkEndpointAdmissionPolicyKind.Disabled,
            "disable must publish a disabled generation");

        await transport.Connection.InjectInt32ResponseAsync(unchecked((long)oldRequest.RequestId));
        Ensure(await oldInvocation == 0, "old invocation result");
        Ensure(policy.ReportCount == 1 && policy.LastReportedToken == 31,
            "disable must not discard the old attempt lease");

        var newInvocation = ClientInvokerTestHelper.InvokeUnaryAsync(client, prepared).AsTask();
        var newRequest = await transport.Connection.WaitForSentPacket(ProtocolV2FrameType.Request);
        await transport.Connection.InjectInt32ResponseAsync(unchecked((long)newRequest.RequestId));
        Ensure(await newInvocation == 0, "new invocation result");
        Ensure(policy.AcquireCount == 1 && policy.ReportCount == 1,
            "disabled future attempts must bypass the retired custom policy");
    }

    [Test]
    public async Task RetryMustObserveThePolicyPublishedBeforeItsNextAttempt()
    {
        var transport = new TestClientTransportFactory();
        var first = new RecordingAdmissionPolicy(token: 41);
        var second = new RecordingAdmissionPolicy(token: 42);
        await using var client = ClientBuilderTestHelper.BuildEndpoint(
            Endpoint("runtime-admission-retry", 5003),
            transport,
            builder =>
            {
                builder.UseEndpointAdmission(first);
                builder.UseRetry(options =>
                {
                    options.MaxAttempts = 2;
                    options.InitialBackoff = TimeSpan.FromMilliseconds(250);
                    options.MaxBackoff = TimeSpan.FromMilliseconds(250);
                    options.JitterRatio = 0;
                });
            });
        await client.ConnectAsync();

        var prepared = await ClientInvokerTestHelper.PrepareAsync(client, transport);
        var invocation = ClientInvokerTestHelper.InvokeIdempotentUnaryAsync(client, prepared).AsTask();
        var firstRequest = await transport.Connection.WaitForSentPacket(ProtocolV2FrameType.Request);
        await InjectErrorAsync(transport, firstRequest, SharpLinkErrorCode.Unavailable);
        await first.Reported.WaitAsync(TimeSpan.FromSeconds(2));
        Ensure(first.ReportCount == 1, "first attempt must report before replacement");

        client.TryUpdateEndpointAdmissionPolicy(second).RequirePublished();
        var secondRequest = await transport.Connection.WaitForSentPacket(ProtocolV2FrameType.Request);
        Ensure(second.AcquireCount == 1,
            "the retry attempt must capture the policy that is current at its own attempt boundary");
        await transport.Connection.InjectInt32ResponseAsync(unchecked((long)secondRequest.RequestId));
        Ensure(await invocation == 0, "retry result");
        Ensure(first.ReportCount == 1 && second.ReportCount == 1,
            "each attempt must report exactly once to its own policy generation");
    }

    [Test]
    public async Task StopMustRejectFurtherAdmissionPublication()
    {
        var transport = new TestClientTransportFactory();
        var policy = new RecordingAdmissionPolicy(token: 51);
        await using var client = ClientBuilderTestHelper.BuildEndpoint(
            Endpoint("runtime-admission-stop", 5004),
            transport);
        client.TryUpdateEndpointAdmissionPolicy(policy).RequirePublished();
        var control = (ISharpLinkClientEndpointAdmissionControl)client;
        var before = control.GetEndpointAdmissionPolicySnapshot();
        Ensure(client.TryUpdateEndpointAdmissionPolicy(policy).Succeeded &&
               control.GetEndpointAdmissionPolicySnapshot() == before && policy.AcquireCount == 0,
            "typed same-policy publication is a no-op and does not execute attempt policy code");

        await client.StopAsync();

        Ensure(control.TryUpdateEndpointAdmissionPolicy(new RecordingAdmissionPolicy(53)).FailureCode ==
               SharpLinkRuntimeConfigurationUpdateFailureCode.LifecycleClosed &&
               client.TryDisableEndpointAdmissionPolicy().FailureCode ==
               SharpLinkRuntimeConfigurationUpdateFailureCode.LifecycleClosed &&
               control.GetEndpointAdmissionPolicySnapshot() == before,
            "Stop closes both endpoint-admission writers without changing the current generation");
    }

    [Test]
    public async Task Temporary1177PhysicalReturnDoesNotWaitForPublicConsumption()
    {
        const int count = 40; // Exhausts the bitmap and exercises the unpooled fallback.
        var transport = new TestClientTransportFactory();
        var oldPolicy = new RecordingAdmissionPolicy(71);
        var nextPolicy = new RecordingAdmissionPolicy(72);
        await using var client = ClientBuilderTestHelper.BuildEndpoint(
            Endpoint("runtime-admission-bitmap", 5051),
            transport,
            builder => builder.UseEndpointAdmission(oldPolicy));
        await client.ConnectAsync();
        var site = await ClientInvokerTestHelper.PrepareAsync(client, transport);

        using var cancel = new CancellationTokenSource();
        var firstValues = new ValueTask<int>[count];
        var firstIds = new long[count];
        for (var i = 0; i < count; i++)
        {
            firstValues[i] = ClientInvokerTestHelper.InvokeUnaryAsync(client, site,
                cancellationToken: i == 0 ? cancel.Token : CancellationToken.None);
            var frame = await transport.Connection.WaitForSentPacket(ProtocolV2FrameType.Request);
            firstIds[i] = unchecked((long)frame.RequestId);
        }

        const System.Reflection.BindingFlags nonPublicInstance =
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var field = typeof(SharpLinkClient).GetField("_retryAttemptOutcomes", nonPublicInstance)!;
        var pool = field.GetValue(client)!;
        var free = pool.GetType().GetField("_free", nonPublicInstance)!;
        Ensure((int)free.GetValue(pool)! == 0 && oldPolicy.AcquireCount == count,
            "32 physical holds exhaust the pool, and all 40 calls still acquire");
        Ensure(oldPolicy.ReportCount == 0, "nothing has completed before the transport reply");

        client.TryUpdateEndpointAdmissionPolicy(nextPolicy).RequirePublished();
        cancel.Cancel();
        for (var i = 1; i < count; i++)
            await transport.Connection.InjectInt32ResponseAsync(firstIds[i], 100 + i);
        await WaitForReturnsAsync(oldPolicy, pool, free);
        Ensure(nextPolicy.ReportCount == 0 && oldPolicy.LastReportedToken == 71,
            "all earlier outcomes report to their original generation before return");

        // No first ValueTask has been consumed. Fill all slots again before reading even one.
        var laterValues = new ValueTask<int>[count];
        var laterIds = new long[count];
        for (var i = 0; i < count; i++)
        {
            laterValues[i] = ClientInvokerTestHelper.InvokeUnaryAsync(client, site);
            var frame = await transport.Connection.WaitForSentPacket(ProtocolV2FrameType.Request);
            laterIds[i] = unchecked((long)frame.RequestId);
        }
        Ensure((int)free.GetValue(pool)! == 0 && nextPolicy.AcquireCount == count,
            "the original retained slots must all be reusable while old handles stay unread");
        Ensure(await firstValues[3] == 103, "a late read must still see its own physical result");
        try
        {
            _ = await firstValues[0];
            throw new InvalidOperationException("cancelled physical request was successful");
        }
        catch (OperationCanceledException exception)
        {
            Ensure(exception.CancellationToken == cancel.Token,
                "the old public result must preserve the original caller token after slot reuse");
        }

        for (var i = 0; i < count; i++)
            await transport.Connection.InjectInt32ResponseAsync(laterIds[i], 1_000 + i);
        await WaitForReturnsAsync(nextPolicy, pool, free);
        Ensure(await laterValues[7] == 1_007, "the replacement result stays separate");
        Ensure(oldPolicy.ReportCount == count && nextPolicy.ReportCount == count &&
               nextPolicy.LastReportedToken == 72, "each physical generation reported once");
        // Deliberately leave the remaining public ValueTasks unread.

        async Task WaitForReturnsAsync(RecordingAdmissionPolicy policy,
            object owner, System.Reflection.FieldInfo freeSlots)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (policy.ReportCount != count || (int)freeSlots.GetValue(owner)! != -1)
                await Task.Delay(1, timeout.Token);
        }
    }

    [Test]
    public async Task Temporary1177CustomRetryAndNewEndpointAdmissionShareOriginalPool()
    {
        var transport = new TestClientTransportFactory();
        await using var client = ClientBuilderTestHelper.BuildEndpoint(
            Endpoint("runtime-admission-mixed-bitmap", 5052), transport);
        ((ISharpLinkClientRetryControl)client).TryUpdateRetryPolicy(
            new BitmapNoRetryPolicy(), new SharpLinkRetryOptions
            {
                MaxAttempts = 2, InitialBackoff = TimeSpan.Zero, MaxBackoff = TimeSpan.Zero, JitterRatio = 0
            }).RequirePublished();
        await client.ConnectAsync();
        var site = await ClientInvokerTestHelper.PrepareAsync(client, transport);

        var first = ClientInvokerTestHelper.InvokeIdempotentUnaryAsync(client, site);
        var a = await transport.Connection.WaitForSentPacket(ProtocolV2FrameType.Request);
        const System.Reflection.BindingFlags privateInstance =
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var poolField = typeof(SharpLinkClient).GetField("_retryAttemptOutcomes", privateInstance)!;
        var pool = poolField.GetValue(client)!;
        var free = pool.GetType().GetField("_free", privateInstance)!;
        Ensure(System.Numerics.BitOperations.PopCount(unchecked((uint)(int)free.GetValue(pool)!)) == 31,
            "custom Retry without endpoint admission must own one original slot");

        var endpoint = new RecordingAdmissionPolicy(91);
        client.TryUpdateEndpointAdmissionPolicy(endpoint).RequirePublished();
        var next = ClientInvokerTestHelper.InvokeUnaryAsync(client, site);
        var b = await transport.Connection.WaitForSentPacket(ProtocolV2FrameType.Request);
        Ensure(a.RequestId != b.RequestId && ReferenceEquals(pool, poolField.GetValue(client)) &&
               System.Numerics.BitOperations.PopCount(unchecked((uint)(int)free.GetValue(pool)!)) == 30,
            "new single-attempt endpoint admission must borrow a different slot of the same pool");
        await transport.Connection.InjectInt32ResponseAsync(unchecked((long)b.RequestId), 22);
        Ensure(await next == 22 && endpoint.ReportCount == 1 && endpoint.LastReportedToken == 91,
            "new policy has exactly one report while earlier custom Retry is still held");
        await transport.Connection.InjectInt32ResponseAsync(unchecked((long)a.RequestId), 11);
        Ensure(await first == 11, "custom Retry's original result is unchanged");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while ((int)free.GetValue(pool)! != -1)
            await Task.Delay(1, timeout.Token);
        Ensure(endpoint.AcquireCount == 1 && endpoint.ReportCount == 1,
            "the earlier custom Retry did not acquire/report to the later endpoint policy");
    }

    private sealed class BitmapNoRetryPolicy : ISharpLinkRetryPolicy
    {
        public SharpLinkRetryDecision Evaluate(in SharpLinkRetryContext context) => new(false, TimeSpan.Zero);
    }

    private sealed class RecordingAdmissionPolicy(long token) : ISharpLinkEndpointAdmissionPolicy
    {
        private readonly TaskCompletionSource _reported =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _acquireCount;
        private int _reportCount;
        private long _lastReportedToken;

        internal int AcquireCount => Volatile.Read(ref _acquireCount);
        internal int ReportCount => Volatile.Read(ref _reportCount);
        internal long LastReportedToken => Volatile.Read(ref _lastReportedToken);
        internal Task Reported => _reported.Task;

        public SharpLinkEndpointAdmissionDecision TryAcquire(
            in SharpLinkEndpointCandidate endpoint,
            in RpcMethodDescriptor method)
        {
            Interlocked.Increment(ref _acquireCount);
            return new SharpLinkEndpointAdmissionDecision(true, token, RetryAfter: null);
        }

        public void Report(in SharpLinkEndpointOutcome outcome, long reportToken)
        {
            Volatile.Write(ref _lastReportedToken, reportToken);
            Interlocked.Increment(ref _reportCount);
            _reported.TrySetResult();
        }
    }
}
