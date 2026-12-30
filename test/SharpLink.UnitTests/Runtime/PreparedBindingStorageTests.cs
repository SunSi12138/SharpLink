using System.IO.Pipelines;
using System.Reflection;

namespace SharpLink.UnitTests.Runtime;

public sealed class PreparedBindingStorageTests
{
    [Test]
    public async Task InvalidationDemotesToTheExactRemainingReceiptAndGrowsOnlyTheRequiredWatermarks()
    {
        await using var session = CreateSession();
        var authority = new VersionSessionAuthority(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var first = Receipt(authority, 0);
        var last = Receipt(authority, ContractBindingWire.BindingLimit - 1);
        session.InstallHandshakeBindings([first, last]);
        var retained = session.CapturePreparedRoute(last.Contract);
        await Assert.That(session.PreparedBindingCount).IsEqualTo(2);

        Invalidate(session, first.BindingId);
        await Assert.That(session.PreparedBindingCount).IsEqualTo(1);
        await Assert.That(session.HasPreparedBinding(first.Contract, first.BindingId)).IsFalse();
        await Assert.That(ReferenceEquals(retained, session.CapturePreparedRoute(last.Contract))).IsTrue();
        await Assert.That(ReferenceEquals(retained, Storage(session))).IsTrue();
        await Assert.That(Watermarks(session).Length).IsEqualTo(4);

        Invalidate(session, last.BindingId);
        var watermarks = Watermarks(session);
        await Assert.That(watermarks.Length).IsEqualTo(ContractBindingWire.BindingLimit);
        await Assert.That(watermarks[0]).IsEqualTo(1u);
        await Assert.That(watermarks[^1]).IsEqualTo(1u);
        await Assert.That(session.PreparedBindingCount).IsEqualTo(0);
        await Assert.That(Storage(session)).IsNull();
        await Assert.That(retained.IsOpenOn(session)).IsFalse();
    }

    [Test]
    public async Task BatchRetirementVisitsTheLastReceiptEvenWhenTheDictionaryIsReleased()
    {
        await using var session = CreateSession();
        var authority = new VersionSessionAuthority(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var one = Receipt(authority, 1);
        var two = Receipt(authority, 2);
        var three = Receipt(authority, 3);
        session.InstallHandshakeBindings([one, two, three]);
        var retained = session.CapturePreparedRoute(three.Contract);
        Invalidate(session, one.BindingId, three.BindingId, two.BindingId);
        await Assert.That(session.PreparedBindingCount).IsEqualTo(0);
        await Assert.That(retained.IsOpenOn(session)).IsFalse();
        await Assert.That(Storage(session)).IsNull();
    }

    [Test]
    public async Task SingleReceiptNeedsNoDictionaryAndRetainsItsAdmissionFenceThroughRetirement()
    {
        await using var session = CreateSession();
        var first = Receipt(new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()), 0);
        await Assert.That(Storage(session)).IsNull();
        session.InstallHandshakeBindings([first]);
        var route = session.CapturePreparedRoute(first.Contract);
        await Assert.That(ReferenceEquals(route, Storage(session))).IsTrue();
        await Assert.That(route.TryEnter(session)).IsTrue();
        try
        {
            await Task.Run(() => Invalidate(session, first.BindingId));
            await Assert.That(session.PreparedBindingCount).IsEqualTo(0);
            await Assert.That(route.TryEnter(session)).IsFalse();
        }
        finally
        {
            route.Leave();
        }
    }

    private static RpcSession CreateSession() => RpcSessionTestFixture.CreateSessionOverTestTransport(
        "compact-bindings", new Pipe().Reader, new Pipe().Writer, RpcSessionTestFixture.ClientOptions());

    private static ContractBindAck Receipt(VersionSessionAuthority authority, int slot)
        => new(ContractBindStatus.Bound, slot + 1, new RpcHash128(1, 1), authority,
            ContractBindingWire.BindingId(slot, 1), new(Guid.NewGuid(), 1),
            [new(17, RpcRouteId.Pack((uint)slot + 1, 1))]);

    private static void Invalidate(RpcSession session, params long[] tokens)
    {
        var writer = new ArrayBufferWriter<byte>();
        ContractBindingWire.WriteInvalidated(writer, tokens);
        session.OnPreparedBindingInvalidated(new ReadOnlySequence<byte>(writer.WrittenMemory));
    }

    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    private static object? Storage(RpcSession session)
    {
        var store = typeof(RpcSession).GetField("_preparedBindings", Private)!.GetValue(session)!;
        return store.GetType().GetField("_storage", Private)!.GetValue(store);
    }

    private static uint[] Watermarks(RpcSession session)
        => (uint[])typeof(RpcSession).GetField("_preparedBindingRetiredThrough", Private)!.GetValue(session)!;
}
