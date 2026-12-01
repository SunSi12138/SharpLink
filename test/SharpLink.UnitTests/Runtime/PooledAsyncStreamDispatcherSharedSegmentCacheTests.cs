using System.Buffers.Binary;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace SharpLink.UnitTests.Runtime;

// Each case installs an isolated budget for private item types. Global serialization also
// keeps the reflection-based ownership snapshots at an explicitly quiescent boundary.
[NotInParallel]
public sealed class PooledAsyncStreamDispatcherSharedSegmentCacheTests
{
    private static readonly TimeSpan CoordinationTimeout = TimeSpan.FromSeconds(30);
    private static readonly ReadOnlySequence<byte> DefaultPayload = new(new byte[sizeof(int)]);

    [Test]
    public async Task ShrinkTransfersCleanCompleteSegmentsToAnotherDispatcherWithoutAliasing()
    {
        var budget = new StreamSegmentCacheBudget();
        using var scope = new CacheScope<Item<IdentityCase>>(budget);
        var firstOwner = new CountingOwner();
        var secondOwner = new CountingOwner();
        var first = Rent<IdentityCase>(firstOwner);
        var second = Rent<IdentityCase>(secondOwner);
        var firstCredit = 0;
        var secondCredit = 0;
        first.SetBytesConsumedCallback((_, _, bytes) => firstCredit += bytes, 201, 1);
        second.SetBytesConsumedCallback((_, _, bytes) => secondCredit += bytes, 202, 1);
        try
        {
            Ensure(!ReferenceEquals(first, second), "the transfer must cross independently owned dispatcher instances");
            await FillAsync(first, 0, 257);
            var retired = OwnedSegments(first);
            Ensure(retired.Length == 6 && first.BufferCapacityForTests == 288,
                "the source must create the original six-segment 257-item burst");
            first.Complete(exception: null);
            await first.DisposeAsync();

            var cached = AssertCacheAccounting<Item<IdentityCase>>(budget);
            Ensure(cached.ToHashSet(ReferenceEqualityComparer.Instance).SetEquals(retired),
                "every detached segment and its two arrays must transfer intact to the cache");
            Ensure(firstOwner.Count == 1 && firstCredit == ExpectedCredit(0, 257),
                "the source must return its physical owner and all item credit exactly once");
            Ensure(first.BufferCapacityForTests == 16 && !retired.Contains(Field(first, "_firstSegment")),
                "the source dispatcher must keep the original shrink-to-16 policy without retaining a cached segment");

            await FillAsync(second, 1000, 257);
            var secondSegments = OwnedSegments(second);
            Ensure(secondSegments.Count(retired.Contains) == 5,
                "the other dispatcher must rent the exact five expansion segments, including both arrays, from the source");
            Ensure(second.BufferCapacityForTests == 288,
                "shared-cache hits must preserve the original logical growth capacities");
            AssertDisjoint(new[] { first, second }, budget);
            var enumerator = second.GetAsyncEnumerator();
            await ReadAsync(enumerator, 1000, 257);
            second.Complete(exception: null);
            Ensure(!await enumerator.MoveNextAsync(), "the reused segments must deliver the complete second sequence once");
            await enumerator.DisposeAsync();
            Ensure(secondOwner.Count == 1 && secondCredit == ExpectedCredit(1000, 257),
                "the destination must neither inherit nor duplicate the previous stream's credit or ownership");
            AssertDisjoint(new[] { first, second }, budget);
            await first.DisposeAsync();
            await second.DisposeAsync();
            Ensure(firstOwner.Count == 1 && secondOwner.Count == 1,
                "repeat disposal must not publish either dispatcher or its segments twice");
        }
        finally
        {
            await CloseAsync(first);
            await CloseAsync(second);
        }
    }

    [Test]
    public async Task ExactSizeCacheHitsPreserveGrowthRetentionAndMaximumBufferedCapacity()
    {
        var budget = new StreamSegmentCacheBudget();
        using var scope = new CacheScope<Item<CapacityCase>>(budget);
        (int Items, int Capacity)[] cases =
        [
            (16, 16), (17, 48), (48, 48), (49, 112), (112, 112),
            (113, 240), (240, 240), (241, 256), (256, 256),
            (257, 288), (4096, 4320)
        ];
        // Construct each destination before seeding the cache so every case begins with
        // the original 16 slots and cannot inherit an earlier dispatcher's retained capacity.
        var destinations = cases.Select(_ => Rent<CapacityCase>()).ToArray();
        var seed = Rent<CapacityCase>();
        try
        {
            await FillAsync(seed, 0, 4096);
            var seedSegments = OwnedSegments(seed).ToHashSet(ReferenceEqualityComparer.Instance);
            seed.Complete(exception: null);
            await seed.DisposeAsync();
            var cacheHits = 0;
            for (var index = 0; index < cases.Length; index++)
            {
                var dispatcher = destinations[index];
                var sample = cases[index];
                await FillAsync(dispatcher, 0, sample.Items);
                var owned = OwnedSegments(dispatcher);
                cacheHits += owned.Count(seedSegments.Contains);
                Ensure(dispatcher.BufferCapacityForTests == sample.Capacity,
                    $"cached segment arrays must not round up logical capacity at {sample.Items} items");
                dispatcher.Complete(exception: null);
                await dispatcher.DisposeAsync();
                Ensure(dispatcher.BufferCapacityForTests == (sample.Capacity > 256 ? 16 : sample.Capacity),
                    $"shared storage must not change the original retention threshold at {sample.Items} items");
                Ensure(!dispatcher.HasRetainedReferencesForTests,
                    "retained dispatchers must clear payloads, codec, callbacks and physical owners");
            }
            Ensure(cacheHits > 0, "the capacity assertions must exercise actual shared-cache identity reuse");
            AssertDisjoint(destinations.Append(seed), budget);
        }
        finally
        {
            await CloseAsync(seed);
            foreach (var dispatcher in destinations)
                await CloseAsync(dispatcher);
        }
    }

    [Test]
    public async Task RegistrationAbortAndPhysicalOwnerCompletionFenceSharedPublication()
    {
        var budget = new StreamSegmentCacheBudget();
        using var scope = new CacheScope<Item<PhysicalCase>>(budget);
        object[] retired = [];
        var owner = new CountingOwner(() =>
        {
            Ensure(Snapshot<Item<PhysicalCase>>().TypeCount == 0,
                "prepared segments must remain unpublished while physical-owner disposal is executing");
            foreach (var segment in retired)
                AssertClearedSegment<Item<PhysicalCase>>(segment);
        });
        var dispatcher = Rent<PhysicalCase>(owner);
        var registration = dispatcher.RetainForRegistration();
        var registrationReleased = false;
        var abort = (IStreamLocalAbortDispatcher)dispatcher;
        var credited = 0;
        dispatcher.SetBytesConsumedCallback((_, _, bytes) => credited += bytes, 203, 2);
        try
        {
            var enumerator = dispatcher.GetAsyncEnumerator();
            await FillAsync(dispatcher, 0, 257);
            retired = OwnedSegments(dispatcher);
            await ReadAsync(enumerator, 0, 49);
            abort.CompleteLocalAbort(new SharpLinkException(SharpLinkErrorCode.DeadlineExceeded, "shared segment cache regression"));
            await enumerator.DisposeAsync();
            abort.RetireLocalAbortBuffer();
            abort.RetireLocalAbortBuffer();
            Ensure(owner.Count == 0 && Snapshot<Item<PhysicalCase>>().TypeCount == 0,
                "logical disposal and abort retirement must not bypass a retained registration");
            Ensure(credited == ExpectedCredit(0, 257), "abort must return delivered and discarded credit once");
            registrationReleased = true;
            dispatcher.ReleaseRegistrationRetention(registration);
            Ensure(owner.Count == 1 && Snapshot<Item<PhysicalCase>>().TypeCount == 6,
                "the last retention and successful physical-owner disposal must release the six prepared segments");
            AssertCacheAccounting<Item<PhysicalCase>>(budget);
        }
        finally
        {
            if (!registrationReleased)
            {
                abort.RetireLocalAbortBuffer();
                dispatcher.ReleaseRegistrationRetention(registration);
            }
            await CloseAsync(dispatcher);
        }

        PooledAsyncStreamDispatcher<Item<PhysicalCase>>.ClearPoolForTests();
        var expected = new InvalidOperationException("physical owner disposal failed");
        var throwingOwner = new CountingOwner(() =>
        {
            Ensure(Snapshot<Item<PhysicalCase>>().TypeCount == 0,
                "throwing physical-owner cleanup must still see no published segments");
            throw expected;
        });
        var failed = Rent<PhysicalCase>(throwingOwner);
        try
        {
            await FillAsync(failed, 0, 257);
            var rejected = OwnedSegments(failed);
            failed.Complete(exception: null);
            var actual = await CaptureFailureAsync(() => failed.DisposeAsync());
            Ensure(ReferenceEquals(actual, expected), "physical-owner failure must preserve its exception");
            Ensure(throwingOwner.Count == 1 && Snapshot<Item<PhysicalCase>>().TypeCount == 0 &&
                PooledAsyncStreamDispatcher<Item<PhysicalCase>>.RetainedCountForTests == 0,
                "failed physical cleanup must publish neither the dispatcher nor its prepared segments");
            foreach (var segment in rejected)
            {
                AssertClearedSegment<Item<PhysicalCase>>(segment);
                Ensure(Field(segment, "FreeNext") is null,
                    "unpublished segments rejected after owner failure must release their temporary links");
            }
        }
        finally
        {
            // The first Dispose above asserts the failure; cleanup only ensures a repeat does
            // not strand the private test type or mask that assertion with the same exception.
            try { await CloseAsync(failed); }
            catch (InvalidOperationException exception) when (ReferenceEquals(exception, expected)) { }
        }
    }

    [Test]
    public async Task ConcurrentStreamsKeepSharedAndActiveOwnershipDisjointAcrossRepeatedLeases()
    {
        var budget = new StreamSegmentCacheBudget();
        using var scope = new CacheScope<Item<ConcurrentCase>>(budget);
        const int workers = 4;
        const int rounds = 24;
        var current = new PooledAsyncStreamDispatcher<Item<ConcurrentCase>>?[workers];
        using var stop = new CancellationTokenSource(CoordinationTimeout);
        var phase = 0;
        using var checkpoint = new Barrier(workers, _ =>
        {
            // Every worker is blocked here: snapshot both ownership domains together,
            // never compare a stale cached snapshot with segments rented afterwards.
            var dispatchers = current.Select(item => item ?? throw new InvalidOperationException("missing concurrent dispatcher")).ToArray();
            Ensure(dispatchers.Distinct(ReferenceEqualityComparer.Instance).Count() == workers,
                "each simultaneous lease must own a different dispatcher");
            AssertDisjoint(dispatchers, budget);
            var expectedCapacity = (phase++ & 1) == 0 ? 288 : 16;
            Ensure(dispatchers.All(item => item.BufferCapacityForTests == expectedCapacity),
                "concurrent cache hits must preserve burst growth and post-return shrink");
        });
        var tasks = new Task[workers];
        try
        {
            for (var worker = 0; worker < workers; worker++)
            {
                var workerId = worker;
                tasks[worker] = LongRunningTestWorker.Run(() =>
                {
                    try
                    {
                        for (var round = 0; round < rounds; round++)
                        {
                            var owner = new CountingOwner();
                            var dispatcher = Rent<ConcurrentCase>(owner);
                            current[workerId] = dispatcher;
                            var credited = 0;
                            dispatcher.SetBytesConsumedCallback((requestId, streamId, bytes) =>
                            {
                                Ensure(requestId == 210 + workerId && streamId == 3,
                                    "shared segments must never carry another stream's credit destination");
                                credited += bytes;
                            }, 210 + workerId, 3);
                            var first = round * 1000;
                            FillAsync(dispatcher, first, 257).GetAwaiter().GetResult();
                            checkpoint.SignalAndWait(stop.Token);
                            var enumerator = dispatcher.GetAsyncEnumerator();
                            ReadAsync(enumerator, first, 257).GetAwaiter().GetResult();
                            dispatcher.Complete(exception: null);
                            Ensure(!enumerator.MoveNextAsync().GetAwaiter().GetResult(), "the current lease must end without extra delivery");
                            enumerator.DisposeAsync().GetAwaiter().GetResult();
                            Ensure(owner.Count == 1 && credited == ExpectedCredit(first, 257),
                                "concurrent full lifecycle must release exactly its own owner and encoded bytes");
                            checkpoint.SignalAndWait(stop.Token);
                        }
                    }
                    catch
                    {
                        stop.Cancel();
                        throw;
                    }
                });
            }
            await Task.WhenAll(tasks).WaitAsync(CoordinationTimeout);
            Ensure(phase == rounds * 2, "every active and returned checkpoint must complete");
        }
        finally
        {
            stop.Cancel();
            foreach (var task in tasks)
                if (task is not null)
                    await LongRunningTestWorker.JoinAsync(task, CoordinationTimeout);
            foreach (var dispatcher in current.Where(item => item is not null).Distinct(ReferenceEqualityComparer.Instance))
                await CloseAsync((PooledAsyncStreamDispatcher<Item<ConcurrentCase>>)dispatcher!);
        }
    }

    [Test]
    public async Task GlobalSegmentCountAndPerTypeCapsRejectExcessWithoutLeakingBudget()
    {
        var budget = new StreamSegmentCacheBudget();
        using var first = new CacheScope<Item<CountA>>(budget);
        using var second = new CacheScope<Item<CountB>>(budget);
        using var third = new CacheScope<Item<CountC>>(budget);
        using var fourth = new CacheScope<Item<CountD>>(budget);
        using var fifth = new CacheScope<Item<CountE>>(budget);
        await SeedBurstsAsync<CountA>(14);
        var firstSnapshot = Snapshot<Item<CountA>>();
        Ensure(firstSnapshot.TypeCount == firstSnapshot.MaxTypeCount,
            "one type must reach its actual cache cap while excess clean segments fall back to collection");
        await SeedBurstsAsync<CountB>(14);
        await SeedBurstsAsync<CountC>(14);
        await SeedBurstsAsync<CountD>(14);
        var full = Snapshot<Item<CountD>>();
        Ensure(full.GlobalCount == full.MaxGlobalCount && full.GlobalPayloadBytes < full.MaxGlobalPayloadBytes,
            "four independently keyed types must share the count cap before exhausting the byte budget");
        await SeedBurstsAsync<CountE>(14);
        var rejected = Snapshot<Item<CountE>>();
        Ensure(rejected.TypeCount == 0 && rejected.GlobalCount == full.GlobalCount &&
            rejected.GlobalPayloadBytes == full.GlobalPayloadBytes,
            "a new type must not bypass a full process-wide segment-count budget");
        AssertCacheAccounting<Item<CountA>>(budget);
        AssertCacheAccounting<Item<CountB>>(budget);
        AssertCacheAccounting<Item<CountC>>(budget);
        AssertCacheAccounting<Item<CountD>>(budget);
        AssertCacheAccounting<Item<CountE>>(budget);
        PooledAsyncStreamDispatcher<Item<CountA>>.ClearPoolForTests();
        PooledAsyncStreamDispatcher<Item<CountB>>.ClearPoolForTests();
        PooledAsyncStreamDispatcher<Item<CountC>>.ClearPoolForTests();
        PooledAsyncStreamDispatcher<Item<CountD>>.ClearPoolForTests();
        PooledAsyncStreamDispatcher<Item<CountE>>.ClearPoolForTests();
        var empty = Snapshot<Item<CountA>>();
        Ensure(empty.GlobalCount == 0 && empty.GlobalPayloadBytes == 0,
            "clearing every contributing type must release precisely its reserved count and array payload bytes");
    }

    [Test]
    public async Task ArrayPayloadByteBudgetRejectsOversizedSegmentsWithoutChangingStreamCapacity()
    {
        var budget = new StreamSegmentCacheBudget();
        using var largeScope = new CacheScope<LargeItem>(budget);
        using var oversizedScope = new CacheScope<OversizedItem>(budget);
        var large = Enumerable.Range(0, 3).Select(_ => RentDefault<LargeItem>()).ToArray();
        var oversized = RentDefault<OversizedItem>();
        try
        {
            foreach (var dispatcher in large)
                await FillDefaultAsync(dispatcher, 257);
            foreach (var dispatcher in large)
            {
                dispatcher.Complete(exception: null);
                await dispatcher.DisposeAsync();
            }
            var full = Snapshot<LargeItem>();
            var smallestPayload = 16L * (Unsafe.SizeOf<LargeItem>() + sizeof(int));
            Ensure(full.GlobalCount < full.MaxGlobalCount && full.TypeCount < full.MaxTypeCount &&
                full.MaxGlobalPayloadBytes - full.GlobalPayloadBytes < smallestPayload,
                "large values must exhaust the array-element byte budget independently of either count cap");
            AssertCacheAccounting<LargeItem>(budget);

            var oversizedSlotPayload = (long)Unsafe.SizeOf<OversizedItem>() + sizeof(int);
            Ensure(full.MaxGlobalPayloadBytes == 1_048_576 &&
                128 * oversizedSlotPayload <= full.MaxGlobalPayloadBytes &&
                256 * oversizedSlotPayload == 1_049_600,
                "a 4 KiB value must fit smaller segments while a 256-slot segment exceeds the actual 1 MiB cache allowance");
            await FillDefaultAsync(oversized, 481);
            Ensure(oversized.BufferCapacityForTests == 736,
                "a cache miss caused by large values must still follow ordinary logical growth");
            var rejectedSegments = OwnedSegments(oversized);
            oversized.Complete(exception: null);
            await oversized.DisposeAsync();
            var rejected = Snapshot<OversizedItem>();
            Ensure(oversized.BufferCapacityForTests == 16 && rejected.TypeCount == 0 &&
                rejected.GlobalCount == full.GlobalCount && rejected.GlobalPayloadBytes == full.GlobalPayloadBytes,
                "oversized cache admission must fall back without retaining or charging those arrays");
            foreach (var segment in rejectedSegments)
            {
                AssertClearedSegment<OversizedItem>(segment);
                Ensure(Field(segment, "FreeNext") is null, "rejected oversized segments must not retain a detached chain");
            }
            PooledAsyncStreamDispatcher<LargeItem>.ClearPoolForTests();
            Ensure(Snapshot<OversizedItem>().GlobalCount == 0 && Snapshot<OversizedItem>().GlobalPayloadBytes == 0,
                "returning the accepted cache contents must exactly undo the byte reservations");

            // With an empty budget, smaller segments fit while a 256-slot segment
            // is intrinsically too large. Use 4 KiB values and the real 1 MiB limit
            // to cover the boundary without very large struct array elements.
            oversized = RentDefault<OversizedItem>();
            await FillDefaultAsync(oversized, 481);
            Ensure(oversized.BufferCapacityForTests == 736,
                "intrinsically oversized expansion segments must still preserve normal stream growth");
            var emptyBudgetReturns = OwnedSegments(oversized);
            Ensure(emptyBudgetReturns.Count(segment => ((Array)Field(segment, "Items")!).Length == 256) == 1,
                "the boundary fixture must actually allocate one intrinsically oversized 256-slot segment");
            oversized.Complete(exception: null);
            await oversized.DisposeAsync();
            var admitted = Snapshot<OversizedItem>();
            var admittedSegments = AssertCacheAccounting<OversizedItem>(budget);
            var admittedCapacities = admittedSegments.Select(segment => ((Array)Field(segment, "Items")!).Length).Order().ToArray();
            Ensure(oversized.BufferCapacityForTests == 16 && admitted.TypeCount == 4 && admitted.GlobalCount == 4 &&
                admitted.TypePayloadBytes == 984_000 && admitted.GlobalPayloadBytes == 984_000 &&
                admittedCapacities.SequenceEqual(new[] { 16, 32, 64, 128 }) &&
                admittedSegments.All(emptyBudgetReturns.Contains),
                "an empty budget must accept exactly four original small segments totaling 240 slots and 984000 payload bytes");
            foreach (var segment in emptyBudgetReturns)
            {
                AssertClearedSegment<OversizedItem>(segment);
                if (((Array)Field(segment, "Items")!).Length == 256)
                    Ensure(!admittedSegments.Contains(segment),
                        "the intrinsically oversized segment must be rejected even when the budget started empty");
                if (!admittedSegments.Contains(segment))
                    Ensure(Field(segment, "FreeNext") is null,
                        "every rejected segment must be detached from the prepared return chain");
            }
            PooledAsyncStreamDispatcher<OversizedItem>.ClearPoolForTests();
            Ensure(Snapshot<OversizedItem>().GlobalCount == 0 && Snapshot<OversizedItem>().GlobalPayloadBytes == 0,
                "clearing the four accepted small segments must release their complete reservation");
        }
        finally
        {
            foreach (var dispatcher in large)
                await CloseAsync(dispatcher);
            await CloseAsync(oversized);
        }
    }

    [Test]
    public void CollectibleItemAndConstructedGenericItemBypassSharedRetention()
    {
        var budget = new StreamSegmentCacheBudget();
        var assembly = AssemblyBuilder.DefineDynamicAssembly(
            new AssemblyName("StreamCacheCollectible" + Guid.NewGuid().ToString("N")),
            AssemblyBuilderAccess.RunAndCollect);
        var itemType = assembly.DefineDynamicModule("Payloads")
            .DefineType("CollectiblePayload", TypeAttributes.Public | TypeAttributes.Class)
            .CreateType()!;
        var listType = typeof(List<>).MakeGenericType(itemType);
        Ensure(itemType.IsCollectible && listType.IsCollectible && !listType.Assembly.IsCollectible,
            "the regression must cover collectible arguments inside a noncollectible generic definition assembly");
        var exercise = typeof(PooledAsyncStreamDispatcherSharedSegmentCacheTests).GetMethod(
            nameof(ExerciseCollectibleType), BindingFlags.Static | BindingFlags.NonPublic)!;
        exercise.MakeGenericMethod(itemType).Invoke(null, [budget]);
        exercise.MakeGenericMethod(listType).Invoke(null, [budget]);
        Ensure(budget.RetainedCount == 0 && budget.RetainedPayloadBytes == 0,
            "collectible closed types must leave no global cache accounting that could outlive their unload");
    }

    private static void ExerciseCollectibleType<T>(StreamSegmentCacheBudget budget)
    {
        using var scope = new CacheScope<T>(budget);
        var dispatcher = RentDefault<T>();
        try
        {
            FillDefaultAsync(dispatcher, 257).GetAwaiter().GetResult();
            var retired = OwnedSegments(dispatcher);
            dispatcher.Complete(exception: null);
            dispatcher.DisposeAsync().GetAwaiter().GetResult();
            Ensure(dispatcher.BufferCapacityForTests == 16 && Snapshot<T>().TypeCount == 0,
                "collectible types must keep shrink semantics while bypassing the shared cache");
            foreach (var segment in retired)
            {
                AssertClearedSegment<T>(segment);
                Ensure(Field(segment, "FreeNext") is null, "collectible arrays must not remain linked by cache preparation");
            }
        }
        finally
        {
            CloseAsync(dispatcher).GetAwaiter().GetResult();
        }
    }

    private static async Task SeedBurstsAsync<TMarker>(int count)
    {
        var dispatchers = Enumerable.Range(0, count).Select(_ => Rent<TMarker>()).ToArray();
        try
        {
            foreach (var dispatcher in dispatchers)
                await FillAsync(dispatcher, 0, 257);
            foreach (var dispatcher in dispatchers)
            {
                dispatcher.Complete(exception: null);
                await dispatcher.DisposeAsync();
            }
        }
        finally
        {
            foreach (var dispatcher in dispatchers)
                await CloseAsync(dispatcher);
        }
    }

    private static PooledAsyncStreamDispatcher<Item<TMarker>> Rent<TMarker>(IDisposable? owner = null)
        => PooledAsyncStreamDispatcher<Item<TMarker>>.Rent(default, ItemCodec<TMarker>.Instance, false, owner);

    private static PooledAsyncStreamDispatcher<T> RentDefault<T>()
        => PooledAsyncStreamDispatcher<T>.Rent(default, DefaultCodec<T>.Instance, payloadNullable: true);

    private static async Task FillAsync<TMarker>(PooledAsyncStreamDispatcher<Item<TMarker>> dispatcher, int first, int count)
    {
        for (var value = first; value < first + count; value++)
        {
            var bytes = new byte[sizeof(int)];
            BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
            await dispatcher.DispatchAsync(new ReadOnlySequence<byte>(bytes), Credit(value));
        }
    }

    private static async Task FillDefaultAsync<T>(PooledAsyncStreamDispatcher<T> dispatcher, int count)
    {
        for (var index = 0; index < count; index++)
            await dispatcher.DispatchAsync(DefaultPayload, 1);
    }

    private static async Task ReadAsync<TMarker>(IAsyncEnumerator<Item<TMarker>> enumerator, int first, int count)
    {
        for (var expected = first; expected < first + count; expected++)
            Ensure(await enumerator.MoveNextAsync() && enumerator.Current.Value == expected,
                "reused segment storage must preserve exact ordered delivery");
    }

    private static async Task CloseAsync<T>(PooledAsyncStreamDispatcher<T> dispatcher)
    {
        dispatcher.Complete(exception: null);
        await dispatcher.DisposeAsync();
    }

    private static int Credit(int value) => value % 7 + 1;
    private static int ExpectedCredit(int first, int count) => Enumerable.Range(first, count).Sum(Credit);
    private static StreamSegmentCacheSnapshot Snapshot<T>()
        => PooledAsyncStreamDispatcher<T>.GetSharedSegmentCacheSnapshotForTests();

    private static object[] OwnedSegments<T>(PooledAsyncStreamDispatcher<T> dispatcher)
    {
        var owned = new List<object>();
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var segment = Field(dispatcher, "_consumerSegment");
        object? last = null;
        while (segment is not null)
        {
            Ensure(seen.Add(segment), "active segments must form a unique acyclic chain");
            Ensure(Field(segment, "FreeNext") is null, "active ownership must detach the cache or instance free link");
            owned.Add(segment);
            last = segment;
            segment = Field(segment, "Next");
        }
        Ensure(ReferenceEquals(last, Field(dispatcher, "_producerSegment")),
            "the producer must own the tail of its own active chain");
        segment = Field(dispatcher, "_freeSegments");
        while (segment is not null)
        {
            Ensure(seen.Add(segment), "instance-free ownership must not overlap the active chain or contain cycles");
            AssertClearedSegment<T>(segment);
            owned.Add(segment);
            segment = Field(segment, "FreeNext");
        }
        Ensure(owned.Sum(item => ((Array)Field(item, "Items")!).Length) == dispatcher.BufferCapacityForTests,
            "owned segments must conserve the dispatcher's exact logical capacity");
        Ensure(seen.Contains(Field(dispatcher, "_firstSegment")!), "the initial segment root must still belong to the dispatcher");
        return owned.ToArray();
    }

    private static object[] AssertCacheAccounting<T>(StreamSegmentCacheBudget budget)
    {
        lock (budget.Gate)
        {
            var cacheType = typeof(PooledAsyncStreamDispatcher<T>).GetNestedType("SharedSegmentCache", BindingFlags.NonPublic)!;
            if (cacheType.ContainsGenericParameters)
                cacheType = cacheType.MakeGenericType(typeof(T));
            var heads = (Array)cacheType.GetField("s_heads", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
            int[] capacities = [16, 32, 64, 128, 256];
            var segments = new List<object>();
            var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
            long payloadBytes = 0;
            for (var bucket = 0; bucket < heads.Length; bucket++)
            {
                var segment = heads.GetValue(bucket);
                while (segment is not null)
                {
                    Ensure(seen.Add(segment), "shared buckets must not duplicate a segment or contain cycles");
                    AssertClearedSegment<T>(segment);
                    var capacity = ((Array)Field(segment, "Items")!).Length;
                    Ensure(capacity == capacities[bucket] && ((Array)Field(segment, "EncodedByteCounts")!).Length == capacity,
                        "cached item and credit arrays must preserve the exact bucket capacity");
                    payloadBytes += ((long)Unsafe.SizeOf<T>() + sizeof(int)) * capacity;
                    segments.Add(segment);
                    segment = Field(segment, "FreeNext");
                }
            }
            var snapshot = Snapshot<T>();
            Ensure(snapshot.TypeCount == segments.Count && snapshot.TypePayloadBytes == payloadBytes,
                "typed budget accounting must match actual reachable segment and array identities");
            Ensure(snapshot.TypeCount >= 0 && snapshot.TypeCount <= snapshot.MaxTypeCount &&
                snapshot.GlobalCount >= snapshot.TypeCount && snapshot.GlobalCount <= snapshot.MaxGlobalCount &&
                snapshot.GlobalPayloadBytes >= payloadBytes && snapshot.GlobalPayloadBytes <= snapshot.MaxGlobalPayloadBytes,
                "shared count and array-element payload-byte reservations must remain within their separate caps");
            return segments.ToArray();
        }
    }

    private static void AssertDisjoint<T>(IEnumerable<PooledAsyncStreamDispatcher<T>> dispatchers, StreamSegmentCacheBudget budget)
    {
        var seen = AssertCacheAccounting<T>(budget).ToHashSet(ReferenceEqualityComparer.Instance);
        foreach (var dispatcher in dispatchers)
            foreach (var segment in OwnedSegments(dispatcher))
                Ensure(seen.Add(segment), "no segment may belong to two dispatchers or to a dispatcher and the shared cache");
    }

    private static void AssertClearedSegment<T>(object segment)
    {
        Ensure(Field(segment, "Next") is null && (int)Field(segment, "Published")! == 0,
            "a retired segment must clear active links and publication metadata");
        if (RuntimeHelpers.IsReferenceOrContainsReferences<T>())
            foreach (var value in (T[])Field(segment, "Items")!)
                Ensure(EqualityComparer<T>.Default.Equals(value, default!),
                    "retired reference-containing payloads must be cleared before shared admission");
        foreach (var bytes in (int[])Field(segment, "EncodedByteCounts")!)
            Ensure(bytes == 0, "retired encoded-byte credit must be cleared before another stream can rent the arrays");
    }

    private static object? Field(object owner, string name)
        => (owner.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
            ?? throw new InvalidOperationException($"missing ownership field {name}")).GetValue(owner);

    private static async Task<Exception> CaptureFailureAsync(Func<ValueTask> operation)
    {
        try { await operation(); }
        catch (Exception exception) { return exception; }
        throw new InvalidOperationException("expected physical-owner disposal to fail");
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private sealed class CacheScope<T> : IDisposable
    {
        internal CacheScope(StreamSegmentCacheBudget budget)
        {
            PooledAsyncStreamDispatcher<T>.ClearPoolForTests();
            PooledAsyncStreamDispatcher<T>.UseSharedSegmentCacheBudgetForTests(budget);
        }

        public void Dispose()
        {
            PooledAsyncStreamDispatcher<T>.ClearPoolForTests();
            PooledAsyncStreamDispatcher<T>.UseSharedSegmentCacheBudgetForTests(StreamSegmentCacheBudget.Shared);
        }
    }

    private sealed record Item<TMarker>(int Value);

    private sealed class ItemCodec<TMarker> : IRpcCodec<Item<TMarker>>
    {
        internal static readonly ItemCodec<TMarker> Instance = new();
        public void Serialize(in Item<TMarker> value, IBufferWriter<byte> buffer) => throw new NotSupportedException();
        public Item<TMarker> Deserialize(in ReadOnlySequence<byte> buffer)
            => new(BinaryPrimitives.ReadInt32LittleEndian(buffer.FirstSpan));
    }

    private sealed class DefaultCodec<T> : IRpcCodec<T>
    {
        internal static readonly DefaultCodec<T> Instance = new();
        public void Serialize(in T value, IBufferWriter<byte> buffer) => throw new NotSupportedException();
        public T? Deserialize(in ReadOnlySequence<byte> buffer) => default;
    }

    private sealed class CountingOwner(Action? onDispose = null) : IDisposable
    {
        private int _count;
        internal int Count => Volatile.Read(ref _count);
        public void Dispose()
        {
            Interlocked.Increment(ref _count);
            onDispose?.Invoke();
        }
    }

    [StructLayout(LayoutKind.Sequential, Size = 4096)]
    private struct LargeItem { }
    [StructLayout(LayoutKind.Sequential, Size = 4096)]
    private struct OversizedItem { }
    private sealed class IdentityCase { }
    private sealed class CapacityCase { }
    private sealed class PhysicalCase { }
    private sealed class ConcurrentCase { }
    private sealed class CountA { }
    private sealed class CountB { }
    private sealed class CountC { }
    private sealed class CountD { }
    private sealed class CountE { }
}
