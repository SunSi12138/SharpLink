using System.Runtime.CompilerServices;
using System.IO.Pipelines;
using SharpLink.Client;

namespace SharpLink.UnitTests.Runtime;

public sealed class LocalMethodSlotTests
{
    [Test]
    public async Task DeclarationAndReceiptOrderAreIndependentAndLookupDoesNotAllocate()
    {
        await using var session = OpenSession();
        var declaration = Contract(long.MaxValue, 11, long.MinValue, -2);
        var cell = new SharpLinkClient.ContractPreparationCell();
        var local = cell.GetMethods(declaration);
        var receipt = Bind(session, 1, -2, long.MaxValue, 11, long.MinValue);
        var indexed = receipt.Acknowledgement.Routes!;
        await Assert.That(ReferenceEquals(local, cell.GetMethods(declaration))).IsTrue();
        await Assert.That(declaration.Methods[0].MethodId).IsEqualTo(long.MaxValue);
        await Assert.That(local[long.MinValue].LocalMethodSlot).IsEqualTo(0);
        await Assert.That(local[long.MaxValue].LocalMethodSlot).IsEqualTo(3);
        foreach (var method in declaration.Methods)
        {
            var slot = local[method.MethodId].LocalMethodSlot;
            await Assert.That(indexed[slot].MethodId).IsEqualTo(method.MethodId);
            await Assert.That(receipt.GetRouteId(method.MethodId, slot)).IsEqualTo(indexed[slot].RouteId);
        }

        var ordinal = local[11].LocalMethodSlot;
        var expected = RpcRouteId.Pack(3, 1);
        // Exercise the exact lookup loop before taking the single strict
        // sample. Keep async continuations outside both allocation counters.
        _ = MeasureLookups(receipt, ordinal, expected);
        var allocated = MeasureLookups(receipt, ordinal, expected);
        await Assert.That(allocated).IsEqualTo(0L);
    }

    [MethodImpl(MethodImplOptions.NoInlining |
        MethodImplOptions.AggressiveOptimization)]
    private static long MeasureLookups(PreparedContractRoute receipt, int ordinal, RpcRouteId expected)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 4096; i++)
            if (receipt.GetRouteId(11, ordinal) != expected)
                throw new InvalidOperationException("The slot must preserve the exact route granted on the wire.");
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    [Test]
    public async Task GenerationChangesAndDifferentProjectionsNeverAliasAnOrdinal()
    {
        await using var session = OpenSession();
        var local = new SharpLinkClient.ContractPreparationCell().GetMethods(Contract(70, 30));
        var slot = local[70].LocalMethodSlot;
        var primary = Bind(session, 1, 70, 30);
        var candidate = Bind(session, 2, 30, 10, 70);
        var policy = new SharpLinkWeightedGenerationRouter(25);
        var pair = primary.Generation;
        pair.Stage(candidate, policy);
        var staged = pair.ReadOpenSelectionOn(session)!;
        var candidateHits = 0;
        for (var i = 0; i < 100; i++)
        {
            if (ReferenceEquals(staged.Select(70, null), candidate))
                candidateHits++;
        }
        await Assert.That(candidateHits).IsEqualTo(25);
        policy.CanaryWeightPercent = 100;
        await Assert.That(staged.Select(70, null).GetRouteId(70, slot)).IsEqualTo(RpcRouteId.Pack(3, 2));
        policy.RollbackToPrimary();
        await Assert.That(pair.ReadOpenSelectionOn(session)!.Select(70, null).GetRouteId(70, slot)).IsEqualTo(RpcRouteId.Pack(1, 1));
        pair.Keep(candidate);
        await primary.Retire();
        await Assert.That(pair.ReadOpenSelectionOn(session)!.Select(70, null).GetRouteId(70, slot)).IsEqualTo(RpcRouteId.Pack(3, 2));
        await Assert.That(primary.IsOpenOn(session)).IsFalse();
        await Assert.That(staged.Select(70, null).TryEnter(session)).IsFalse();

        var subset = Bind(session, 3, 70);
        await Assert.That(subset.GetRouteId(70, slot)).IsEqualTo(RpcRouteId.Pack(1, 3));
        try
        {
            _ = subset.GetRouteId(30, local[30].LocalMethodSlot);
            throw new InvalidOperationException("An omitted method must never borrow a different method's route.");
        }
        catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.Unimplemented) { }
    }

    private static RpcSession OpenSession()
        => RpcSessionTestFixture.CreateSessionOverTestTransport(
            "local-slots", new Pipe().Reader, new Pipe().Writer, RpcSessionTestFixture.ClientOptions());

    private static SharpLinkGeneratedContractDescriptor Contract(params long[] ids)
        => new(typeof(LocalMethodSlotTests), "Slots", 1, "contract",
            Array.ConvertAll(ids, id => new SharpLinkGeneratedMethodDescriptor(
                "Operation", "in", "out", "method", new(1, id, RpcMethodKind.Unary, true, false, false, null))),
            static (_, _) => throw new NotSupportedException(), static _ => throw new NotSupportedException());

    private static PreparedContractRoute Bind(RpcSession session, int generation, params long[] ids)
    {
        var routes = new RpcMethodRoute[ids.Length];
        for (var i = 0; i < ids.Length; ++i)
            routes[i] = new(ids[i], RpcRouteId.Pack((uint)(i + 1), (ulong)generation));
        return new PreparedContractRoute(session, new ContractBindAck(ContractBindStatus.Bound, 1,
            new RpcHash128(1, 1), default, ContractBindingWire.BindingId(generation, 1),
            new VersionTarget(Guid.NewGuid(), generation), routes));
    }
}
