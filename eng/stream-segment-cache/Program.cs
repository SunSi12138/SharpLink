using System.Buffers;
using System.Reflection;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using SharpLink.Abstractions;
using SharpLink.Runtime;

// Identical measurement code is installed in the two exact source snapshots.
// The synchronous workloads deliberately isolate dispatcher/segment allocation.
internal static class Program
{
    private const int LongItems = 48 * 4096;
    private const int StreamCount = 4096;
    private static readonly ReadOnlySequence<byte> Payload = new(new byte[] { 1 });
    private static object? s_injected;

    private static int Main(string[] args)
    {
        if (args.Length != 2)
            throw new ArgumentException("Usage: probe <output.json> <normal|inject>");
        var inject = args[1] == "inject";
        Require(inject || args[1] == "normal", "Unknown allocation control.");
        Inject();
        for (var i = 0; i < 16; i++)
        {
            _ = GC.GetTotalAllocatedBytes(precise: true);
            _ = GC.GetAllocatedBytesForCurrentThread();
        }

        // Keep this first: no reflection snapshot, evidence reset, pool clear or
        // intentional Item dispatcher preparation precedes the measured call.
        var first = FirstUseStream();
        var rows = new[]
        {
            first, Control(inject), LongStream(inject),
            Streams(16, inject), Streams(65, inject), Streams(257, inject),
            ColdStream(), SaturatedWaves(inject), ConcurrentStreams(inject)
        };
        var result = new
        {
            schema = 2,
            scope = "instrumented dispatcher; no transport or RPC; concurrency is a separate case",
            injection = inject,
            runtime = RuntimeInformation.FrameworkDescription,
            runtimeVersion = Environment.Version.ToString(),
            os = RuntimeInformation.OSDescription,
            architecture = RuntimeInformation.ProcessArchitecture.ToString(),
            processors = Environment.ProcessorCount,
            serverGc = GCSettings.IsServerGC,
            gcLatencyMode = GCSettings.LatencyMode.ToString(),
            tieredCompilation = Environment.GetEnvironmentVariable("DOTNET_TieredCompilation"),
            cacheBudgetUnits = "array element storage only; excludes object/array headers and bookkeeping",
            rows
        };
        File.WriteAllText(args[0], JsonSerializer.Serialize(result,
            new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }

    private static Row FirstUseStream()
    {
        var tracker = new Tracker();
        var codec = new ItemCodec();
        var start = ReadStart();
        Stream(257, codec, tracker, false);
        var measured = ReadEnd(start);
        Require(tracker.Returns == 1 && tracker.Credited == 257 && tracker.LastReturnedCapacity == 16,
            "First-use lifecycle did not reconcile.");
        return MakeRow("first-use-257", 1, 257, 1, tracker.LastReturnedCapacity,
            tracker.PeakCapacity, measured, default, default, 0, 0, 0, 257, 1, 0,
            default, CacheState.Read());
    }

    private static Row Control(bool inject)
    {
        for (var i = 0; i < 4096; i++)
            ControlBody(i, false);
        Collect();
        var start = ReadStart();
        long checksum = 0;
        for (var i = 0; i < LongItems; i++)
            checksum += ControlBody(i, inject);
        var measured = ReadEnd(start);
        Require(checksum == (long)LongItems * (LongItems - 1) / 2, "Control count mismatch.");
        return new Row("empty-driver", LongItems, 0, 0, 0, 0, 0, 0, 0,
            measured, default, default, 0, 0, inject ? LongItems : 0, 0, 0, 0,
            default, default);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ControlBody(int value, bool inject)
    {
        if (inject)
            Inject();
        return value;
    }

    private static Row LongStream(bool inject)
    {
        PooledAsyncStreamDispatcher<Item>.ClearPoolForTests();
        var tracker = new Tracker();
        var codec = new ItemCodec();
        var warmStart = ReadStart();
        var dispatcher = Rent(codec, tracker);
        var enumerator = dispatcher.GetAsyncEnumerator();
        Cycle(dispatcher, enumerator, 48 * 100, codec, false);
        var warmup = ReadEnd(warmStart);
        Require(dispatcher.BufferCapacityForTests == 48, "Long-stream warm capacity changed.");
        var expectedFirst = codec.Next;
        var creditedBefore = tracker.Credited;
        var before = CacheState.Read();
        ResetEvidence();
        Collect();
        var start = ReadStart();
        Cycle(dispatcher, enumerator, LongItems, codec, inject);
        var measured = ReadEnd(start);
        var expansions = PooledAsyncStreamDispatcher<Item>.EvidenceSegmentExpansions;
        var recycles = PooledAsyncStreamDispatcher<Item>.EvidenceSegmentRecycles;
        var creations = PooledAsyncStreamDispatcher<Item>.EvidenceSegmentCreations;
        var capacity = dispatcher.BufferCapacityForTests;
        Require(codec.Next - expectedFirst == LongItems, "Long-stream item count mismatch.");
        Require(tracker.Credited - creditedBefore == LongItems, "Long-stream credit mismatch.");
        Require(expansions == LongItems / 24 && recycles == expansions,
            "Long-stream transfer count mismatch.");
        Require(capacity == 48 && creations == 0, "Long-stream capacity grew during reuse.");
        Require(tracker.Returns == 0, "The active physical owner returned early.");
        var returnStart = ReadStart();
        Return(dispatcher, enumerator);
        var cleanup = ReadEnd(returnStart);
        Require(tracker.Returns == 1, "Long-stream physical owner did not return exactly once.");
        Require(PooledAsyncStreamDispatcher<Item>.RetainedCountForTests == 1,
            "Long-stream dispatcher did not return physically.");
        return new Row("held-crossing", LongItems, LongItems, 1, expansions, recycles,
            creations, capacity, capacity, measured, cleanup, warmup, 1, 4800,
            inject ? LongItems : 0, LongItems, 1, 0, before, CacheState.Read());
    }

    private static Row Streams(int items, bool inject)
    {
        PooledAsyncStreamDispatcher<Item>.ClearPoolForTests();
        var tracker = new Tracker();
        var codec = new ItemCodec();
        var warmStart = ReadStart();
        for (var i = 0; i < 64; i++)
            Stream(items, codec, tracker, false);
        var warmup = ReadEnd(warmStart);
        var beforeItems = codec.Next;
        var beforeCredits = tracker.Credited;
        var beforeReturns = tracker.Returns;
        var before = CacheState.Read();
        ResetEvidence();
        Collect();
        var start = ReadStart();
        for (var i = 0; i < StreamCount; i++)
            Stream(items, codec, tracker, inject);
        var measured = ReadEnd(start);
        var expansions = PooledAsyncStreamDispatcher<Item>.EvidenceSegmentExpansions;
        var recycles = PooledAsyncStreamDispatcher<Item>.EvidenceSegmentRecycles;
        Require(codec.Next - beforeItems == (long)items * StreamCount, "Lifecycle item count mismatch.");
        Require(tracker.Credited - beforeCredits == (long)items * StreamCount, "Lifecycle credit mismatch.");
        Require(tracker.Returns - beforeReturns == StreamCount, "Lifecycle physical return mismatch.");
        Require(PooledAsyncStreamDispatcher<Item>.RetainedCountForTests == 1,
            "Lifecycle did not return its dispatcher.");
        Require(items != 16 || expansions == 0 && recycles == 0,
            "No-crossing lifecycle unexpectedly crossed a segment.");
        Require(items != 65 || expansions != 0 && expansions == recycles,
            "Crossing lifecycle did not actually recycle its segments.");
        Require(items != 257 || tracker.LastReturnedCapacity == 16,
            "The over-threshold lifecycle did not shrink to its original capacity.");
        Require(items == 257 || tracker.PeakCapacity <= 256,
            "The retained lifecycle grew past the retention threshold.");
        return MakeRow($"lifecycle-{items}", StreamCount, (long)items * StreamCount,
            StreamCount, tracker.LastReturnedCapacity, tracker.PeakCapacity, measured, default,
            warmup, 64, 64L * items, inject ? StreamCount : 0,
            (long)items * StreamCount, StreamCount, 0, before, CacheState.Read());
    }

    private static Row ColdStream()
    {
        // ClearPool also clears the candidate's cache for this T. Generic/JIT
        // preparation has already occurred; first-use is reported separately.
        PooledAsyncStreamDispatcher<Item>.ClearPoolForTests();
        var tracker = new Tracker();
        var codec = new ItemCodec();
        var before = CacheState.Read();
        Require(!before.HasSharedCache || before.TypeCount == 0, "Cold cache was not empty.");
        ResetEvidence();
        Collect();
        var start = ReadStart();
        Stream(257, codec, tracker, false);
        var measured = ReadEnd(start);
        Require(tracker.Returns == 1 && tracker.Credited == 257 && tracker.LastReturnedCapacity == 16,
            "Cold-stream lifecycle did not reconcile.");
        return MakeRow("cold-cache-257", 1, 257, 1, tracker.LastReturnedCapacity,
            tracker.PeakCapacity, measured, default, default, 0, 0, 0, 257, 1, 0,
            before, CacheState.Read());
    }

    private static Row SaturatedWaves(bool inject)
    {
        const int width = 32;
        const int items = 4096;
        const int waves = 8;
        PooledAsyncStreamDispatcher<Item>.ClearPoolForTests();
        var dispatchers = new PooledAsyncStreamDispatcher<Item>[width];
        var enumerators = new IAsyncEnumerator<Item>[width];
        var codecs = new ItemCodec[width];
        var trackers = new Tracker[width];
        for (var i = 0; i < width; i++)
        {
            codecs[i] = new ItemCodec();
            trackers[i] = new Tracker();
        }
        var warmStart = ReadStart();
        for (var i = 0; i < 2; i++)
            Wave(dispatchers, enumerators, codecs, trackers, items, false);
        var warmup = ReadEnd(warmStart);
        var before = CacheState.Read();
        ResetEvidence();
        Collect();
        var start = ReadStart();
        for (var i = 0; i < waves; i++)
            Wave(dispatchers, enumerators, codecs, trackers, items, inject);
        var measured = ReadEnd(start);
        for (var i = 0; i < width; i++)
        {
            Require(trackers[i].Credited == (waves + 2L) * items && trackers[i].Returns == waves + 2,
                "Saturated wave credit or physical return mismatch.");
            Require(trackers[i].LastReturnedCapacity == 16, "Saturated wave did not shrink.");
        }
        Require(PooledAsyncStreamDispatcher<Item>.EvidenceSegmentCreations > 0,
            "Saturated wave must exceed retained cache capacity and exercise allocation fallback.");
        return MakeRow("saturated-32x4096", width * waves, width * (long)waves * items,
            width * waves, 16, trackers[0].PeakCapacity, measured, default,
            warmup, width * 2, width * 2L * items, inject ? width * waves : 0,
            width * (long)waves * items, width * waves, 0, before, CacheState.Read());
    }

    private static void Wave(PooledAsyncStreamDispatcher<Item>[] dispatchers,
        IAsyncEnumerator<Item>[] enumerators, ItemCodec[] codecs, Tracker[] trackers,
        int items, bool inject)
    {
        for (var stream = 0; stream < dispatchers.Length; stream++)
        {
            var dispatcher = Rent(codecs[stream], trackers[stream]);
            dispatchers[stream] = dispatcher;
            enumerators[stream] = dispatcher.GetAsyncEnumerator();
            for (var item = 0; item < items; item++)
                Dispatch(dispatcher);
            trackers[stream].PeakCapacity = Math.Max(trackers[stream].PeakCapacity,
                dispatcher.BufferCapacityForTests);
        }
        // All streams own their complete working sets simultaneously. No stream
        // can borrow another stream's segments until that stream physically ends.
        for (var stream = 0; stream < dispatchers.Length; stream++)
        {
            var first = codecs[stream].Next - items;
            for (var item = 0; item < items; item++)
                Consume(enumerators[stream], first + item);
            Return(dispatchers[stream], enumerators[stream]);
            if (inject)
                Inject();
        }
    }

    private static Row ConcurrentStreams(bool inject)
    {
        const int workers = 16;
        const int streamsPerWorker = 128;
        const int items = 257;
        PooledAsyncStreamDispatcher<Item>.ClearPoolForTests();
        using var group = new WorkerGroup(workers, streamsPerWorker, items);
        var warmStart = ReadStart();
        for (var i = 0; i < 4; i++)
            group.Run(false);
        var warmup = ReadEnd(warmStart);
        var before = CacheState.Read();
        ResetEvidence();
        Collect();
        var start = ReadStart();
        group.Run(inject);
        var measured = ReadEnd(start);
        var workerBytes = group.LastWorkerThreadBytes;
        group.VerifyCompletedPhases(5);
        return MakeRow("concurrent-16x257", workers * streamsPerWorker,
            workers * (long)streamsPerWorker * items, workers * streamsPerWorker,
            16, group.PeakCapacity, measured, default, warmup,
            4L * workers * streamsPerWorker, 4L * workers * streamsPerWorker * items,
            inject ? workers * streamsPerWorker : 0,
            workers * (long)streamsPerWorker * items, workers * streamsPerWorker,
            workerBytes, before, CacheState.Read());
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Stream(int items, ItemCodec codec, Tracker tracker, bool inject)
    {
        var dispatcher = Rent(codec, tracker);
        var enumerator = dispatcher.GetAsyncEnumerator();
        var first = codec.Next;
        for (var item = 0; item < items; item++)
            Dispatch(dispatcher);
        for (var item = 0; item < items; item++)
            Consume(enumerator, first + item);
        tracker.PeakCapacity = Math.Max(tracker.PeakCapacity, dispatcher.BufferCapacityForTests);
        Return(dispatcher, enumerator);
        if (inject)
            Inject();
    }

    private static void Cycle(PooledAsyncStreamDispatcher<Item> dispatcher,
        IAsyncEnumerator<Item> enumerator, int items, ItemCodec codec, bool inject)
    {
        for (var item = 0; item < items; item++)
        {
            var expected = codec.Next;
            Dispatch(dispatcher);
            Consume(enumerator, expected);
            if (inject)
                Inject();
        }
    }

    private static PooledAsyncStreamDispatcher<Item> Rent(ItemCodec codec, Tracker tracker)
    {
        var dispatcher = PooledAsyncStreamDispatcher<Item>.Rent(
            default, codec, payloadNullable: false, physicalOwner: tracker);
        tracker.ActiveDispatcher = dispatcher;
        dispatcher.SetBytesConsumedCallback(tracker.Callback, requestId: 17, streamId: 3);
        return dispatcher;
    }

    private static void Dispatch(PooledAsyncStreamDispatcher<Item> dispatcher)
    {
        var dispatch = dispatcher.DispatchAsync(Payload);
        Require(dispatch.IsCompletedSuccessfully, "Unexpected asynchronous dispatch.");
        dispatch.GetAwaiter().GetResult();
    }

    private static void Consume(IAsyncEnumerator<Item> enumerator, long expected)
    {
        var move = enumerator.MoveNextAsync();
        Require(move.IsCompletedSuccessfully, "Unexpected asynchronous consumption.");
        Require(move.GetAwaiter().GetResult(), "Stream ended before the item was delivered.");
        Require(enumerator.Current.Sequence == expected, "Duplicate, lost, or reordered item.");
    }

    private static void Return(PooledAsyncStreamDispatcher<Item> dispatcher, IAsyncEnumerator<Item> enumerator)
    {
        dispatcher.Complete(exception: null);
        var end = enumerator.MoveNextAsync();
        Require(end.IsCompletedSuccessfully && !end.GetAwaiter().GetResult(), "Stream did not finish.");
        var disposal = enumerator.DisposeAsync();
        Require(disposal.IsCompletedSuccessfully, "Unexpected asynchronous disposal.");
        disposal.GetAwaiter().GetResult();
    }

    private static void ResetEvidence()
    {
        PooledAsyncStreamDispatcher<Item>.EvidenceSegmentExpansions = 0;
        PooledAsyncStreamDispatcher<Item>.EvidenceSegmentRecycles = 0;
        PooledAsyncStreamDispatcher<Item>.EvidenceSegmentCreations = 0;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Row MakeRow(string name, long operations, long items, long streams,
        int retained, int peak, Counters measured, Counters cleanup, Counters warmup,
        long warmupStreams, long warmupItems, long injected, long credited, long returned,
        long workerBytes, CacheState before, CacheState after)
        => new(name, operations, items, streams,
            PooledAsyncStreamDispatcher<Item>.EvidenceSegmentExpansions,
            PooledAsyncStreamDispatcher<Item>.EvidenceSegmentRecycles,
            PooledAsyncStreamDispatcher<Item>.EvidenceSegmentCreations,
            retained, peak, measured, cleanup, warmup, warmupStreams, warmupItems,
            injected, credited, returned, workerBytes, before, after);

    private static void Collect()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    private static Counters ReadStart()
        => new(GC.GetTotalAllocatedBytes(precise: true), GC.GetAllocatedBytesForCurrentThread());

    private static Counters ReadEnd(Counters before)
    {
        var thread = GC.GetAllocatedBytesForCurrentThread();
        return new Counters(GC.GetTotalAllocatedBytes(precise: true) - before.ProcessBytes,
            thread - before.ThreadBytes);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Inject() => Volatile.Write(ref s_injected, new byte[64]);

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private readonly record struct Item(long Sequence);
    private readonly record struct Counters(long ProcessBytes, long ThreadBytes);
    private sealed record Row(string Case, long SuccessfulOperations, long Items, long Streams,
        long SegmentExpansions, long SegmentRecycles, long SegmentCreations,
        int RetainedCapacity, int PeakCapacity, Counters ActiveWindow, Counters ReturnWindow,
        Counters WarmupWindow, long WarmupStreams, long WarmupItems, long InjectedObjects,
        long CreditedBytes, long PhysicalReturns, long WorkerThreadBytes,
        CacheState CacheBefore, CacheState CacheAfter);

    private readonly record struct CacheState(bool HasSharedCache, int TypeCount,
        long TypePayloadBytes, int GlobalCount, long GlobalPayloadBytes,
        int MaxTypeCount, int MaxGlobalCount, long MaxGlobalPayloadBytes)
    {
        // Reflection and boxing happen only between allocation windows. The
        // control binary need not grow a fake production cache API.
        internal static CacheState Read()
        {
            var method = typeof(PooledAsyncStreamDispatcher<Item>).GetMethod(
                "GetSharedSegmentCacheSnapshotForTests", BindingFlags.Static | BindingFlags.NonPublic);
            if (method is null)
                return default;
            var snapshot = method.Invoke(null, null)
                ?? throw new InvalidOperationException("Missing shared-cache snapshot.");
            long Number(string name) => Convert.ToInt64(snapshot.GetType().GetProperty(name)!.GetValue(snapshot));
            var result = new CacheState(true, checked((int)Number("TypeCount")), Number("TypePayloadBytes"),
                checked((int)Number("GlobalCount")), Number("GlobalPayloadBytes"),
                checked((int)Number("MaxTypeCount")), checked((int)Number("MaxGlobalCount")),
                Number("MaxGlobalPayloadBytes"));
            Require(result.TypeCount >= 0 && result.TypeCount <= result.MaxTypeCount &&
                result.GlobalCount >= result.TypeCount && result.GlobalCount <= result.MaxGlobalCount &&
                result.GlobalPayloadBytes >= result.TypePayloadBytes &&
                result.GlobalPayloadBytes <= result.MaxGlobalPayloadBytes,
                "Shared-cache count or payload budget was exceeded.");
            return result;
        }
    }

    private sealed class ItemCodec : IRpcCodec<Item>
    {
        internal long Next;
        public Item Deserialize(in ReadOnlySequence<byte> payload) => new(Next++);
        public void Serialize(in Item item, IBufferWriter<byte> writer) => throw new NotSupportedException();
    }

    private sealed class Tracker : IDisposable
    {
        internal readonly Action<long, ushort, int> Callback;
        internal long Credited;
        internal long Returns;
        internal int LastReturnedCapacity;
        internal int PeakCapacity;
        internal PooledAsyncStreamDispatcher<Item>? ActiveDispatcher;
        internal Tracker() => Callback = Credit;
        public void Dispose()
        {
            // Inspect at the physical-owner boundary, before the dispatcher can
            // be rented by another worker. Reading it after Dispose returns is
            // a race with its next generation in the concurrent workload.
            LastReturnedCapacity = (ActiveDispatcher
                ?? throw new InvalidOperationException("Physical owner has no active dispatcher."))
                .BufferCapacityForTests;
            ActiveDispatcher = null;
            Returns++;
        }
        private void Credit(long request, ushort stream, int bytes)
        {
            Require(request == 17 && stream == 3 && bytes > 0, "Credit identity mismatch.");
            Credited += bytes;
        }
    }

    private sealed class WorkerGroup : IDisposable
    {
        private readonly Barrier _barrier;
        private readonly CancellationTokenSource _abort = new();
        private readonly Worker[] _workers;
        private readonly int _streams;
        private readonly int _items;
        private Exception? _error;
        private volatile bool _stop;
        private volatile bool _inject;

        internal WorkerGroup(int count, int streams, int items)
        {
            _barrier = new Barrier(count + 1);
            _streams = streams;
            _items = items;
            _workers = new Worker[count];
            for (var i = 0; i < count; i++)
            {
                var worker = new Worker();
                _workers[i] = worker;
                worker.Thread = new Thread(() => Execute(worker)) { IsBackground = true };
                worker.Thread.Start();
            }
        }

        internal long LastWorkerThreadBytes => _workers.Sum(worker => worker.ThreadBytes);
        internal int PeakCapacity => _workers.Max(worker => worker.Tracker.PeakCapacity);

        internal void Run(bool inject)
        {
            _inject = inject;
            Rendezvous();
            Rendezvous();
            if (_error is not null)
                throw new InvalidOperationException("Concurrent workload failed.", _error);
        }

        internal void VerifyCompletedPhases(int phases)
        {
            foreach (var worker in _workers)
            {
                Require(worker.Tracker.Returns == (long)phases * _streams &&
                    worker.Tracker.Credited == (long)phases * _streams * _items &&
                    worker.Codec.Next == worker.Tracker.Credited &&
                    worker.Tracker.LastReturnedCapacity == 16,
                    "Concurrent worker counts, byte credit or physical return do not reconcile.");
            }
        }

        private void Execute(Worker worker)
        {
            try
            {
                while (true)
                {
                    Rendezvous();
                    if (_stop)
                        return;
                    var before = GC.GetAllocatedBytesForCurrentThread();
                    for (var stream = 0; stream < _streams; stream++)
                        Stream(_items, worker.Codec, worker.Tracker, _inject);
                    worker.ThreadBytes = GC.GetAllocatedBytesForCurrentThread() - before;
                    Rendezvous();
                }
            }
            catch (Exception exception)
            {
                Interlocked.CompareExchange(ref _error, exception, null);
                _abort.Cancel();
            }
        }

        private void Rendezvous()
        {
            if (!_barrier.SignalAndWait(TimeSpan.FromSeconds(45), _abort.Token))
                throw new TimeoutException("Concurrent worker barrier timed out.");
        }

        public void Dispose()
        {
            _stop = true;
            if (!_abort.IsCancellationRequested)
                Rendezvous();
            foreach (var worker in _workers)
                Require(worker.Thread!.Join(TimeSpan.FromSeconds(5)), "A concurrent worker did not terminate.");
            _barrier.Dispose();
            _abort.Dispose();
        }

        private sealed class Worker
        {
            internal readonly ItemCodec Codec = new();
            internal readonly Tracker Tracker = new();
            internal Thread? Thread;
            internal long ThreadBytes;
        }
    }
}
