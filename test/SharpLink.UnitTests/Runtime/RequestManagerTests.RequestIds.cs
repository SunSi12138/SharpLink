using System.Reflection;

namespace SharpLink.UnitTests.Runtime;

public partial class PendingRequestTableTests
{
    [Test]
    public async Task OccupiedWrappedSlotShouldAdvanceIdToAnotherFreeSlot()
    {
        var manager = CreateTable(4);
        var longRequest = manager.Rent<int>(out var longRequestId);

        for (var index = 0; index < 3; index++)
        {
            var shortRequest = manager.Rent<int>(out var shortRequestId);
            var shortPayload = SInt32Payload;
            Ensure(manager.Dispatch(shortRequestId, ref shortPayload), "short request dispatch");
            _ = await shortRequest.AsValueTask();
        }

        var fourthRequest = manager.Rent<int>(out var fourthRequestId);
        Ensure(((fourthRequestId >> 1) & 3) != ((longRequestId >> 1) & 3), "collision should advance request ID");
        Ensure(manager.Count == 2, "collision probing should use another free slot");
        var payload = SInt32Payload;
        Ensure(manager.Dispatch(fourthRequestId, ref payload), "probed slot should dispatch");
        _ = await fourthRequest.AsValueTask();

        var healthyRequest = manager.Rent<int>(out var healthyRequestId);
        payload = SInt32Payload;
        Ensure(manager.Dispatch(healthyRequestId, ref payload), "free slot after collision should remain usable");
        _ = await healthyRequest.AsValueTask();

        payload = SInt32Payload;
        Ensure(manager.Dispatch(longRequestId, ref payload), "long request should remain registered");
        _ = await longRequest.AsValueTask();
    }

    [Test]
    public async Task DefaultCapacityShouldRejectRequest65537AsResourceExhausted()
    {
        var manager = CreateTable();
        var operations = new RpcRequestOperation<int>[TableCapacity];
        for (var index = 0; index < operations.Length; index++)
            operations[index] = manager.Rent<int>(out _);

        ExpectResourceExhausted(() => manager.Rent<int>(out _));

        var failure = new SharpLinkException(SharpLinkErrorCode.ConnectionClosed, "test cleanup");
        manager.FailAllPendingRequests(failure);
        foreach (var operation in operations)
            await EnsureThrows<SharpLinkException>(operation.AsValueTask(), "test cleanup");
    }

    [Test]
    public async Task DispatchShouldNotDropCurrentPendingWhenStaleResponseArrives()
    {
        var manager = CreateTable();

        var op1 = manager.Rent<int>(out var requestId1);
        var payload = SInt32Payload;
        Ensure(manager.Dispatch(requestId1, ref payload), "request1 should dispatch");
        _ = await op1.AsValueTask();

        SetNextId(manager, requestId1 + 2L * (TableCapacity - 1));
        var op2 = manager.Rent<int>(out var requestId2);
        Ensure(requestId2 - requestId1 == 2L * TableCapacity, "request ids should reuse same slot");

        payload = SInt32Payload;
        Ensure(!manager.Dispatch(requestId1, ref payload), "stale response should be rejected");

        payload = SInt32Payload;
        Ensure(manager.Dispatch(requestId2, ref payload), "current pending should still dispatch");
        _ = await op2.AsValueTask();
    }

    [Test]
    public async Task DispatchErrorShouldNotDropCurrentPendingWhenStaleErrorArrives()
    {
        var manager = CreateTable();

        var op1 = manager.Rent<int>(out var requestId1);
        var payload = SInt32Payload;
        Ensure(manager.Dispatch(requestId1, ref payload), "request1 should dispatch");
        _ = await op1.AsValueTask();

        SetNextId(manager, requestId1 + 2L * (TableCapacity - 1));
        var op2 = manager.Rent<int>(out var requestId2);

        Ensure(!manager.DispatchError(requestId1, new InvalidOperationException("stale")), "stale error should be rejected");
        Ensure(manager.DispatchError(requestId2, new ApplicationException("boom")), "current error should dispatch");
        await EnsureThrows<ApplicationException>(op2.AsValueTask(), "boom");
    }

    [Test]
    public async Task RequestIdWrapShouldSkipZeroAndKeepFullIdentity()
    {
        var manager = CreateTable(4);
        SetNextId(manager, long.MaxValue - 2);

        var beforeWrap = manager.Rent<int>(out var beforeWrapId);
        var afterWrap = manager.Rent<int>(out var afterWrapId);
        Ensure(beforeWrapId == long.MaxValue, "last positive request ID");
        Ensure(afterWrapId == long.MinValue + 1, "request ID should preserve all 64 bits across wrap");
        Ensure(afterWrapId != 0, "request ID zero is reserved");

        var payload = SInt32Payload;
        Ensure(manager.Dispatch(afterWrapId, ref payload), "wrapped request should dispatch by full ID");
        _ = await afterWrap.AsValueTask();
        payload = SInt32Payload;
        Ensure(manager.Dispatch(beforeWrapId, ref payload), "pre-wrap request should remain independent");
        _ = await beforeWrap.AsValueTask();
    }

    [Test]
    public async Task ListenerWrapShouldSkipZeroAndPreserveTheStreamAndUnaryDomains()
    {
        using var table = new OutboundPendingTable(
            4, PendingRequestTableTestFixture.Codecs, PendingRequestTableTestFixture.Owner,
            TimeProvider.System, PeerTransportRole.Listener);
        SetNextId(table, -4);

        var stream = table.RegisterStream(PendingCallKind.ServerStreaming, new NoopStreamDispatcher(), default, default);
        var unary = table.Rent<int>(out var id);
        var oneWay = table.AllocateRequestId();
        Ensure(stream == -2 && id == 2 && oneWay == 4,
            "listener streams, unary calls and one-way requests must share a nonzero even sequence");
        Ensure(table.TryAcceptStreamData(stream) && !table.TryAcceptStreamData(stream ^ 1),
            "opposite-domain data must not reach the stream at the same index");
        var payload = SInt32Payload;
        Ensure(!table.Dispatch(id ^ 1, ref payload) && table.Dispatch(id, ref payload),
            "only the matching even response may claim the pending unary call");
        _ = await unary.AsValueTask();
        Ensure(table.TryComplete(stream, PendingCallCompletionReason.RemoteStreamComplete) &&
            table.Count == 0 && table.ActiveCount == 0, "the wrapped stream must drain once");
    }

    [Test]
    [Arguments(PeerTransportRole.Dialer)]
    [Arguments(PeerTransportRole.Listener)]
    public void OneRequestDomainShouldUseAllStreamAndCancellationStripes(PeerTransportRole role)
    {
        const int stripes = 32;
        var map = new StripedLongMap<object>(new RuntimeConcurrencyOptions { StripeCount = stripes });
        using var table = new OutboundPendingTable(
            stripes, PendingRequestTableTestFixture.Codecs, PendingRequestTableTestFixture.Owner,
            TimeProvider.System, role);
        for (var i = 0; i < stripes; i++)
            map.Set(table.AllocateRequestId(), new object());

        var field = typeof(StripedLongMap<object>).GetField("_maps", BindingFlags.Instance | BindingFlags.NonPublic);
        var maps = (Dictionary<long, object>[])field!.GetValue(map)!;
        foreach (var stripe in maps)
            Ensure(stripe.Count == 1, "a full request window must occupy every stripe exactly once");
    }

    private static void SetNextId(PendingRequestTable manager, long nextId)
    {
        var field = typeof(PendingRequestTable).GetField("_nextId", BindingFlags.Instance | BindingFlags.NonPublic);
        if (field is null)
            throw new Exception("cannot find _nextId field");

        field.SetValue(manager, nextId);
    }
}
