using System.Buffers;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using SharpLink.Abstractions;
using SharpLink.Runtime;

// This probe requires the identical instrumentation installed by run.py in both
// source snapshots. It measures dispatcher allocation, not RPC throughput/latency.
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
        Inject(); // JIT and static initialization precede all counters.
        for (var i = 0; i < 16; i++)
        {
            _ = GC.GetTotalAllocatedBytes(precise: true);
            _ = GC.GetAllocatedBytesForCurrentThread();
        }

        var rows = new[]
        {
            Control(inject),
            LongStream(inject),
            Streams(16, inject),
            Streams(65, inject),
            Streams(257, inject),
            ColdStream()
        };
        var result = new
        {
            schema = 1,
            scope = "instrumented dispatcher; synchronous single worker; no transport or RPC",
            injection = inject,
            runtime = RuntimeInformation.FrameworkDescription,
            runtimeVersion = Environment.Version.ToString(),
            os = RuntimeInformation.OSDescription,
            architecture = RuntimeInformation.ProcessArchitecture.ToString(),
            processors = Environment.ProcessorCount,
            serverGc = GCSettings.IsServerGC,
            gcLatencyMode = GCSettings.LatencyMode.ToString(),
            tieredCompilation = Environment.GetEnvironmentVariable("DOTNET_TieredCompilation"),
            rows
        };
        File.WriteAllText(args[0], JsonSerializer.Serialize(result,
            new JsonSerializerOptions { WriteIndented = true }));
        return 0;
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
        return new Row("empty-driver", LongItems, 0, 0, 0, 0, 0, 0,
            measured, default, inject ? LongItems : 0, 0, 0);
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
        var dispatcher = Rent(codec, tracker);
        var enumerator = dispatcher.GetAsyncEnumerator();
        // At this boundary the 16/32 segments are warm, and the active 32 segment
        // is full. Every measured 48 items then performs two actual transfers.
        Cycle(dispatcher, enumerator, 48 * 100, codec, false);
        Require(dispatcher.BufferCapacityForTests == 48, "Long-stream warm capacity changed.");
        var expectedFirst = codec.Next;
        var creditedBefore = tracker.Credited;
        ResetEvidence();
        Collect();
        var start = ReadStart();
        Cycle(dispatcher, enumerator, LongItems, codec, inject);
        var measured = ReadEnd(start);
        var expansions = PooledAsyncStreamDispatcher<Item>.EvidenceSegmentExpansions;
        var recycles = PooledAsyncStreamDispatcher<Item>.EvidenceSegmentRecycles;
        var capacity = dispatcher.BufferCapacityForTests;
        Require(codec.Next - expectedFirst == LongItems, "Long-stream item count mismatch.");
        Require(tracker.Credited - creditedBefore == LongItems, "Long-stream credit mismatch.");
        Require(expansions == LongItems / 24 && recycles == expansions,
            "Long-stream transfer count mismatch.");
        Require(capacity == 48, "Long-stream capacity grew during reuse.");
        Require(tracker.Returns == 0, "The active physical owner returned early.");

        var returnStart = ReadStart();
        Return(dispatcher, enumerator);
        var cleanup = ReadEnd(returnStart);
        Require(tracker.Returns == 1, "Long-stream physical owner was not returned exactly once.");
        Require(PooledAsyncStreamDispatcher<Item>.RetainedCountForTests == 1,
            "Long-stream dispatcher did not return physically.");
        return new Row("held-crossing", LongItems, LongItems, 1, expansions, recycles,
            capacity, capacity, measured, cleanup, inject ? LongItems : 0, LongItems, 1);
    }

    private static Row Streams(int items, bool inject)
    {
        PooledAsyncStreamDispatcher<Item>.ClearPoolForTests();
        var tracker = new Tracker();
        var codec = new ItemCodec();
        for (var i = 0; i < 64; i++)
            Stream(items, codec, tracker, false);
        var beforeItems = codec.Next;
        var beforeCredits = tracker.Credited;
        var beforeReturns = tracker.Returns;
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
        return new Row($"lifecycle-{items}", StreamCount, (long)items * StreamCount,
            StreamCount, expansions, recycles, tracker.LastReturnedCapacity, tracker.PeakCapacity,
            measured, default,
            inject ? StreamCount : 0, (long)items * StreamCount, StreamCount);
    }

    private static Row ColdStream()
    {
        // The closed generic type and JIT are already warm. ClearPool makes this a
        // genuine new dispatcher/segment preparation, not first-type initialization.
        PooledAsyncStreamDispatcher<Item>.ClearPoolForTests();
        var tracker = new Tracker();
        var codec = new ItemCodec();
        ResetEvidence();
        Collect();
        var start = ReadStart();
        Stream(257, codec, tracker, false);
        var measured = ReadEnd(start);
        Require(tracker.Returns == 1 && tracker.Credited == 257 && tracker.LastReturnedCapacity == 16,
            "Cold-stream lifecycle did not reconcile.");
        return new Row("cold-dispatcher-warm-type", 1, 257, 1,
            PooledAsyncStreamDispatcher<Item>.EvidenceSegmentExpansions,
            PooledAsyncStreamDispatcher<Item>.EvidenceSegmentRecycles,
            tracker.LastReturnedCapacity, tracker.PeakCapacity, measured, default, 0, 257, 1);
    }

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
        tracker.LastReturnedCapacity = dispatcher.BufferCapacityForTests;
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
    }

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
        long SegmentExpansions, long SegmentRecycles, int RetainedCapacity, int PeakCapacity,
        Counters ActiveWindow, Counters ReturnWindow, long InjectedObjects,
        long CreditedBytes, long PhysicalReturns);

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

        internal Tracker() => Callback = Credit;
        public void Dispose() => Returns++;

        private void Credit(long request, ushort stream, int bytes)
        {
            Require(request == 17 && stream == 3 && bytes > 0, "Credit identity mismatch.");
            Credited += bytes;
        }
    }
}
