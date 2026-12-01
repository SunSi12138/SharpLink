using System.Buffers.Binary;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;

namespace SharpLink.UnitTests.Runtime;

[NotInParallel("dispatcher-pool")]
public sealed class StreamSegmentPoolScopeTests
{
    private const int Oversized = 257;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    [Test]
    public async Task OversizedReturnFeedsDifferentDispatcherWithoutChangingItemsOrCredits()
    {
        using var context = NewContext();
        using var other = NewContext();
        var scope = context.NeutralStreamSegments!;
        PooledAsyncStreamDispatcher<ProbeItem>.ClearPoolForTests();
        var first = Rent(scope);
        var second = Rent(scope);
        try
        {
            Ensure(!ReferenceEquals(first, second), "both dispatchers were rented before either was returned");
            await FillAsync(first, 1000, Oversized);
            first.Complete(exception: null);
            await first.DisposeAsync();
            Ensure(first.BufferCapacityForTests == 16 && !HasScope(first),
                "oversized cleanup must retain only clean initial private storage in the dispatcher");
            Ensure(scope.GetSnapshot() is { RetainedSegments: 5, RentHits: 0 },
                "all detached segments should be retained inside the opted-in scope");
            Ensure(other.NeutralStreamSegments!.TryRent<ProbeItem>(32) is null,
                "another context must not see these arrays");

            // This also checks both array payloads after abandonment, including a struct with refs.
            var prepared = scope.TryRent<ProbeItem>(32)!;
            Ensure(prepared is { Published: 0, Next: null, FreeNext: null },
                "a hit should be unlinked before handing the segment back");
            for (var index = 0; index < prepared.Items.Length; index++)
            {
                Ensure(prepared.Items[index].Reference is null, "a reference-bearing value type must be cleared");
                Ensure(prepared.EncodedByteCounts[index] == 0, "encoded byte counts must be scrubbed");
            }
            scope.ReturnPreparedChain<ProbeItem>(prepared);

            var credited = 0;
            var creditCount = 0;
            second.SetBytesConsumedCallback((requestId, streamId, bytes) =>
            {
                Ensure(requestId == 71 && streamId == 3, "a reused segment must not change the credit route");
                credited += bytes;
                creditCount++;
            }, 71, 3);
            var before = scope.GetSnapshot().RentHits;
            await FillAsync(second, 2000, Oversized);
            Ensure(second.BufferCapacityForTests == 288, "the stock 257-item growth boundary must be unchanged");
            Ensure(scope.GetSnapshot().RentHits == before + 5, "every expansion should hit the exact typed capacity");
            second.Complete(exception: null);
            await using var reader = second.GetAsyncEnumerator();
            var expectedCredits = 0;
            for (var index = 0; index < Oversized; index++)
            {
                Ensure(await reader.MoveNextAsync(), "an accepted item must not be dropped");
                Ensure(reader.Current.Value == 2000 + index && reader.Current.Reference is not null,
                    "a recycled segment must not change item values, references or order");
                expectedCredits += Credit(index);
            }
            Ensure(!await reader.MoveNextAsync(), "a recycled segment must not duplicate an item");
            Ensure(credited == expectedCredits && creditCount == Oversized, "every item must return its own credit once");
            await reader.DisposeAsync();

            var warmed = scope.GetSnapshot();
            for (var repeat = 0; repeat < 8; repeat++)
            {
                var next = Rent(scope);
                await FillAsync(next, 3000, Oversized);
                next.Complete(exception: null);
                await next.DisposeAsync();
                var after = scope.GetSnapshot();
                Ensure(after.RetainedSegments == warmed.RetainedSegments && after.RetainedBytes == warmed.RetainedBytes,
                    "identical repeated bursts must not accumulate an unused 16-slot spare per lease");
                Ensure(after.RentHits == warmed.RentHits + 5 * (repeat + 1), "every warmed expansion must reuse storage");
            }
        }
        finally
        {
            first.Complete(exception: null);
            second.Complete(exception: null);
            await first.DisposeAsync();
            await second.DisposeAsync();
            PooledAsyncStreamDispatcher<ProbeItem>.ClearPoolForTests();
        }
    }

    [Test]
    public async Task RetirementWinsOverBlockedPhysicalOwnerAndNeverFallsBackToReplacement()
    {
        var budget = new StreamSegmentPoolBudget();
        var retiring = new StreamSegmentPoolScope(budget);
        var replacement = new StreamSegmentPoolScope(budget);
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var old = Rent(retiring, new CallbackOwner(() =>
        {
            entered.TrySetResult();
            Ensure(release.Wait(Timeout), "the test must release physical owner cleanup");
        }));
        var fresh = Rent(replacement);
        Task? oldReturn = null;
        try
        {
            retiring.ReturnPreparedChain<int>(new(64));
            await FillAsync(old, 0, Oversized);
            old.Complete(exception: null);
            oldReturn = Task.Run(async () => await old.DisposeAsync());
            await entered.Task.WaitAsync(Timeout);
            Ensure(retiring.GetSnapshot().RetainedSegments == 1,
                "no segment may publish while its original physical owner is still disposing");

            retiring.Seal();
            retiring.Seal();
            Ensure(retiring.GetSnapshot() is { IsSealed: true, RetainedSegments: 0, RetainedBytes: 0 },
                "retirement must refund every credit exactly once");
            Ensure(budget.GetSnapshot().RetainedBytes == 0, "the old generation's aggregate charge must be refunded");
            await FillAsync(fresh, 0, Oversized);
            Ensure(replacement.GetSnapshot().RentHits == 0, "a replacement must not rent from its predecessor");
            fresh.Complete(exception: null);
            await fresh.DisposeAsync();
            var replacementSnapshot = replacement.GetSnapshot();
            Ensure(replacementSnapshot.RetainedSegments == 5, "the replacement must retain its own storage");

            release.Set();
            await oldReturn.WaitAsync(Timeout);
            Ensure(replacement.GetSnapshot() == replacementSnapshot,
                "old return must not publish into the replacement, even with the same item Type");
            Ensure(retiring.GetSnapshot() is { IsSealed: true, RetainedSegments: 0, RetainedBytes: 0 },
                "an old return after seal must not resurrect a cache");
            Ensure(budget.GetSnapshot().RetainedSegments == replacementSnapshot.RetainedSegments,
                "the shared aggregate must contain only the replacement's charge");
        }
        finally
        {
            release.Set();
            if (oldReturn is not null)
                await oldReturn.WaitAsync(Timeout);
            else
            {
                old.Complete(exception: null);
                await old.DisposeAsync();
            }
            fresh.Complete(exception: null);
            await fresh.DisposeAsync();
            retiring.Seal();
            replacement.Seal();
            PooledAsyncStreamDispatcher<ProbeItem>.ClearPoolForTests();
        }
    }

    [Test]
    public async Task ThrowingPhysicalOwnerCannotPublishCleanedSegments()
    {
        using var context = NewContext();
        var scope = context.NeutralStreamSegments!;
        PooledAsyncStreamDispatcher<ProbeItem>.ClearPoolForTests();
        var h = Rent(scope, new CallbackOwner(static () => throw new ExpectedOwnerFailure()));
        try
        {
            await FillAsync(h, 0, Oversized);
            h.Complete(exception: null);
            try
            {
                await h.DisposeAsync();
                throw new InvalidOperationException("expected physical owner failure");
            }
            catch (ExpectedOwnerFailure)
            {
                Ensure(scope.GetSnapshot().RetainedSegments == 0, "failed physical cleanup must not publish");
                Ensure(PooledAsyncStreamDispatcher<ProbeItem>.RetainedCountForTests == 0, "the dispatcher is not reusable either");
                Ensure(!HasScope(h), "failed cleanup may not pin the scope from the dispatcher");
            }
        }
        finally
        {
            await h.DisposeAsync();
            PooledAsyncStreamDispatcher<ProbeItem>.ClearPoolForTests();
        }
    }

    [Test]
    public void BudgetBoundsBothCountAndBytesAndUsesExactCapacity()
    {
        var budget = new StreamSegmentPoolBudget();
        var scopes = new StreamSegmentPoolScope[5];
        for (var index = 0; index < scopes.Length; index++)
        {
            var scope = scopes[index] = new StreamSegmentPoolScope(budget);
            for (var item = 0; item <= StreamSegmentPoolScope.MaxRetainedSegments; item++)
                scope.ReturnPreparedChain<int>(new(16));
        }
        Ensure(scopes[0].GetSnapshot().RetainedSegments == StreamSegmentPoolScope.MaxRetainedSegments,
            "one generation must not monopolize the full context");
        Ensure(budget.GetSnapshot().RetainedSegments == StreamSegmentPoolBudget.MaxRetainedSegments,
            "generations must share the aggregate segment cap");
        Ensure(scopes[^1].GetSnapshot().RetainedSegments == 0, "an over-budget return must drop its entry");

        foreach (var scope in scopes)
            scope.Seal();
        Ensure(budget.GetSnapshot() is { RetainedSegments: 0, RetainedBytes: 0 }, "sealing all scopes must refund the budget");

        var huge = new StreamSegmentPoolScope(budget);
        for (var item = 0; item < 5; item++)
            huge.ReturnPreparedChain<WideItem>(new(256));
        var snapshot = budget.GetSnapshot();
        Ensure(snapshot.RetainedSegments is > 0 and < 5 &&
            snapshot.RetainedBytes <= StreamSegmentPoolBudget.MaxRetainedBytes,
            "inline element storage and array headers must count toward the byte cap");
        Ensure(huge.TryRent<WideItem>(128) is null && huge.TryRent<int>(256) is null,
            "even an available segment cannot substitute a different capacity or type");
        Ensure(huge.TryRent<WideItem>(256) is not null && budget.GetSnapshot().RentHits == 1,
            "an exact hit must release budget and count once");
        huge.Seal();
        Ensure(budget.GetSnapshot() is { RetainedSegments: 0, RetainedBytes: 0, RentHits: 1 },
            "retirement must preserve only the monotonic hit count");
    }

    [Test]
    public void CollectibleClosedGenericOnlyRetainsUnderItsExactOwningAssembly()
    {
        var left = EmitCollectibleType();
        var right = EmitCollectibleType();
        Ensure(left.Assembly.FullName == right.Assembly.FullName && !ReferenceEquals(left.Assembly, right.Assembly),
            "the test needs distinct collectible generations with the same assembly name");
        var budget = new StreamSegmentPoolBudget();
        var owner = new StreamSegmentPoolScope(budget, left.Assembly);
        var foreign = new StreamSegmentPoolScope(budget, right.Assembly);
        var neutral = new StreamSegmentPoolScope(budget);
        var leftShape = typeof(List<>).MakeGenericType(left.MakeArrayType());
        var mixedShape = typeof(Dictionary<,>).MakeGenericType(left, right);
        Ensure(leftShape.IsCollectible && mixedShape.IsCollectible, "closed generic shapes must exercise collectible classification");
        TryPoolAsClosedType(leftShape, owner);
        TryPoolAsClosedType(leftShape, foreign);
        TryPoolAsClosedType(leftShape, neutral);
        TryPoolAsClosedType(mixedShape, owner);
        Ensure(owner.GetSnapshot() is { RetainedSegments: 1, RentHits: 1 }, "the exact owner must pool its nested collectible shape");
        Ensure(foreign.GetSnapshot().RetainedSegments == 0 && neutral.GetSnapshot().RetainedSegments == 0,
            "an identical name and a neutral runtime are not ownership proofs");
        owner.Seal();
        Ensure(budget.GetSnapshot().RetainedSegments == 0, "the owned collectible shape must be removed on seal");
    }

    [Test]
    public void ContextDisposalSealsNeutralScopeAndRejectsAllFurtherReturns()
    {
        using var disabled = new SharpLinkRuntimeContextBuilder().Build(includeGeneratedAssemblyCatalog: false);
        Ensure(disabled.NeutralStreamSegments is null, "default runtime must remain opted out");
        using var context = NewContext();
        var scope = context.NeutralStreamSegments!;
        scope.ReturnPreparedChain<int>(new(32));
        Ensure(context.GetStreamSegmentPoolSnapshot().RetainedSegments == 1, "context sees budget charge");
        context.Dispose();
        scope.ReturnPreparedChain<int>(new(32));
        Ensure(scope.TryRent<int>(32) is null, "old handles cannot rent after context disposal");
        Ensure(context.GetStreamSegmentPoolSnapshot() is { IsSealed: true, RetainedSegments: 0, RetainedBytes: 0 },
            "context disposal refunds and seals all owned storage");
    }

    private static SharpLinkRuntimeContext NewContext()
        => new SharpLinkRuntimeContextBuilder().Configure(static options => options.EnableCrossCallStreamSegmentPooling = true)
            .Build(includeGeneratedAssemblyCatalog: false);

    private static PooledAsyncStreamDispatcher<ProbeItem> Rent(StreamSegmentPoolScope scope, IDisposable? owner = null)
        => PooledAsyncStreamDispatcher<ProbeItem>.Rent(default, ProbeCodec.Instance, payloadNullable: false,
            physicalOwner: owner, streamSegments: scope);

    private static async Task FillAsync(PooledAsyncStreamDispatcher<ProbeItem> dispatcher, int start, int count)
    {
        var bytes = new byte[4];
        var input = new ReadOnlySequence<byte>(bytes);
        for (var index = 0; index < count; index++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(bytes, start + index);
            await dispatcher.DispatchAsync(input, Credit(index));
        }
    }

    private static bool HasScope(PooledAsyncStreamDispatcher<ProbeItem> dispatcher)
        => typeof(PooledAsyncStreamDispatcher<ProbeItem>)
            .GetField("_streamSegments", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(dispatcher) is not null;

    private static int Credit(int index) => index % 13 + 1;

    private static Type EmitCollectibleType()
        => AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("SameGeneration"), AssemblyBuilderAccess.RunAndCollect)
            .DefineDynamicModule("Fixture")
            .DefineType("PluginDto", TypeAttributes.Public)
            .CreateType()!;

    private static void TryPoolAsClosedType(Type type, StreamSegmentPoolScope scope)
        => typeof(StreamSegmentPoolScopeTests).GetMethod(nameof(TryPool), BindingFlags.NonPublic | BindingFlags.Static)!
            .MakeGenericMethod(type).Invoke(null, [scope]);

    private static void TryPool<T>(StreamSegmentPoolScope scope)
    {
        scope.ReturnPreparedChain<T>(new(32));
        if (scope.TryRent<T>(32) is { } hit)
            scope.ReturnPreparedChain<T>(hit);
    }

    private static void Ensure(bool condition, string reason)
    {
        if (!condition)
            throw new InvalidOperationException(reason);
    }

    private readonly record struct ProbeItem(int Value, object? Reference);

    private sealed class ProbeCodec : IRpcCodec<ProbeItem>
    {
        internal static readonly ProbeCodec Instance = new();
        private static readonly object Marker = new();

        public ProbeItem Deserialize(in ReadOnlySequence<byte> data) =>
            new(BinaryPrimitives.ReadInt32LittleEndian(data.FirstSpan), Marker);

        public void Serialize(in ProbeItem item, IBufferWriter<byte> writer)
            => throw new NotSupportedException();
    }

    [InlineArray(256)]
    private struct WideItem { private int _first; }

    private sealed class CallbackOwner(Action callback) : IDisposable
    {
        public void Dispose() => callback();
    }

    private sealed class ExpectedOwnerFailure : Exception;
}
