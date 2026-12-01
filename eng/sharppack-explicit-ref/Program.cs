using System.Buffers;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text.Json;
using SharpLink.Abstractions;
using SharpLink.Runtime;
using SharpLink.Serializer.SharpPack;
using SharpPack;

namespace SharpPackRefExperiment;

internal static class Program
{
    private const int DefaultOperations = 30_000;

    public static async Task<int> Main(string[] args)
    {
        using var stockScope = new SharpPackRpcCodecAdapter().CreateScope();
        var stock = (SharpPackRpcCodec<Reading>)stockScope.CreateCodec<Reading>();
        var v1 = stockScope.CreateCodec<ReadingV1>();
        var ctor = stockScope.CreateCodec<ConstructorReading>();
        var reused = new ExclusiveReadingDecoder();
        var customFresh = reused.CreateFreshControl();

        TestValidPayloads(stock, v1, customFresh, reused);
        TestAbsentFields(stock, v1, reused);
        TestMalformedAndOwnership(stock, reused);
        TestConstructorReplacement(ctor);
        var sidecarFormatter = TestGeneratedSharpLinkSidecarReplacement();
        TestIndependentScratchSlots(stock, reused);
        TestCollectibleCodecGraph();
        await TestOrdinaryStreamOwnsPublishedValues(stock).ConfigureAwait(false);

        Console.WriteLine(JsonSerializer.Serialize(new
        {
            kind = "functional",
            status = "passed",
            runtime = RuntimeInformation.FrameworkDescription,
            os = RuntimeInformation.OSDescription,
            arch = RuntimeInformation.ProcessArchitecture.ToString(),
            tiered = Environment.GetEnvironmentVariable("DOTNET_TieredCompilation"),
            concurrentGc = GC.GetConfigurationVariables().GetValueOrDefault("ConcurrentGC"),
            stockFormatter = stock.Context.GetFormatter<Reading>().GetType().FullName,
            sidecarFormatter,
            adapter = typeof(SharpPackRpcCodec).Assembly.GetName().Version?.ToString(),
            sharpPack = typeof(SharpPackSerializer).Assembly.GetName().Version?.ToString()
        }));

        if (args is ["verify"])
            return 0;

        int ops = args is [var n] ? int.Parse(n, System.Globalization.CultureInfo.InvariantCulture) : DefaultOperations;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(ops);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(ops, 1_000_000);
        Benchmarks(stock, v1, customFresh, reused, ops);
        MeasureValueShape(stockScope, ops);
        return 0;
    }

    private static void TestValidPayloads(
        IRpcCodec<Reading> stock,
        IRpcCodec<ReadingV1> v1,
        IRpcCodec<Reading> customFresh,
        ExclusiveReadingDecoder reused)
    {
        Reading? slot = null;
        var previous = slot;
        foreach (var value in new[]
        {
            Make(1, 0), Make(2, 16), Make(3, 125), Make(4, 4, "批次🌿"), Make(5, 1024),
            Make(6, 2048), Make(-7, 4), Make(8, 0), Make(9, null), Make(10, 16, string.Empty)
        })
        {
            var encoded = Encode(stock, value);
            Expect(encoded.SequenceEqual(Encode(customFresh, value)), "custom formatter must preserve canonical bytes");
            var expected = stock.Deserialize(new ReadOnlySequence<byte>(encoded));
            var seg = Segmented(encoded);
            reused.Read(seg, ref slot);
            Expect(SameValue(expected, slot), "segmented production bytes must round trip through the ref fixture");
            Expect(SameValue(customFresh.Deserialize(seg), slot), "same-format fresh is behaviorally equivalent");
            Expect(previous is null || ReferenceEquals(previous, slot), "mutable root must be stable while valid");
            previous = slot;
        }

        var oversized = new ReadOnlySequence<byte>(Encode(stock, Make(11, 2048)));
        var small = new ReadOnlySequence<byte>(Encode(stock, Make(12, 16)));
        reused.Read(oversized, ref slot);
        var oldLargeList = slot?.Samples;
        reused.Read(small, ref slot);
        Expect(oldLargeList is { Capacity: > FreshEquivalentReadingFormatter.MaxReusableSampleCapacity } &&
            slot?.Samples is { Capacity: <= FreshEquivalentReadingFormatter.MaxReusableSampleCapacity } &&
            !ReferenceEquals(oldLargeList, slot.Samples), "large list must not be retained across another operation");

        var oldSmallList = slot?.Samples;
        reused.Read(small, ref slot);
        Expect(ReferenceEquals(oldSmallList, slot?.Samples), "bounded list storage should be reused");
        var legacy = new ReadOnlySequence<byte>(Encode(v1, new ReadingV1 { Id = 13, Stamp = 14 }));
        reused.Read(legacy, ref slot);
        Expect(slot is { Id: 13, Stamp: 14, Samples: null, Tag: null }, "V1 must release previously present V2 fields");
    }

    private static void TestAbsentFields(
        SharpPackRpcCodec<Reading> stock, IRpcCodec<ReadingV1> v1, ExclusiveReadingDecoder reused)
    {
        var shortPayload = new ReadOnlySequence<byte>(Encode(v1, new ReadingV1 { Id = 42, Stamp = 123 }));
        var old = Make(6, 16, "stale");
        Reading? uncheckedSlot = old;
        var read = SharpPackSerializer.Deserialize(in shortPayload, ref uncheckedSlot, stock.Context);
        Expect(read == shortPayload.Length, "short raw payload must otherwise be valid");
        Expect(ReferenceEquals(old, uncheckedSlot) && uncheckedSlot is { Id: 42, Stamp: 123, Samples.Count: 16, Tag: "stale" },
            "pinned upstream generated overwrite must show the stale omitted-field hazard");
        var expected = stock.Deserialize(shortPayload);
        Expect(expected is { Id: 42, Stamp: 123, Samples: null, Tag: null }, "fresh stock omitted-field behavior");

        var oldFull = Make(7, 16, "never retain");
        Reading? exclusiveSlot = oldFull;
        reused.Read(shortPayload, ref exclusiveSlot);
        Expect(ReferenceEquals(oldFull, exclusiveSlot) && SameValue(expected, exclusiveSlot),
            "exclusive mode must overwrite into fresh-equivalent absent-member defaults");

        var full = Encode(stock, Make(8, 16, "full"));
        const int requiredPrefixLength = 1 + sizeof(int) + sizeof(long);
        foreach (var prefix in new[]
        {
            new byte[] { 0 }, new byte[] { 1 }.Concat(full.AsSpan(1, sizeof(int)).ToArray()).ToArray(),
            shortPayload.ToArray(), new byte[] { 3 }.Concat(full.AsSpan(1, requiredPrefixLength - 1 + sizeof(int) + 16 * sizeof(int)).ToArray()).ToArray()
        })
        {
            exclusiveSlot = Make(23, 125, "discard");
            var payload = Segmented(prefix);
            reused.Read(payload, ref exclusiveSlot);
            Expect(SameValue(stock.Deserialize(payload), exclusiveSlot), "all legal shorter member counts must agree with stock");
        }
    }

    private static void TestMalformedAndOwnership(SharpPackRpcCodec<Reading> stock, ExclusiveReadingDecoder reused)
    {
        var valid = Encode(stock, Make(99, 16, "complete-member-text"));
        var validBytes = new ReadOnlySequence<byte>(valid);
        var trailing = valid.Append((byte)7).ToArray();
        var truncated = valid[..^1];

        // Intentionally retain an alias for this diagnostic only. A reused List<int> is
        // mutated before the following malformed Tag is rejected, even if the root
        // scalar assignments were staged. Thus internal scratch must not be published.
        Reading? old = Make(6, 16, "old");
        Reading? oldAlias = old;
        ExpectDataLoss(reused, Segmented(truncated), ref old);
        Expect(old is null && oldAlias!.Samples![0] == 99,
            "dropping the slot is required; a previously exposed alias would not be failure-atomic");

        old = Make(6, 16, "old");
        oldAlias = old;
        ExpectDataLoss(reused, Segmented(trailing), ref old);
        Expect(old is null && oldAlias.Id == 99,
            "trailing bytes must fail after partial overwrite and discard the entire graph");
        reused.Read(validBytes, ref old);
        Expect(old is not null && !ReferenceEquals(oldAlias, old), "retry must allocate a new target after invalidation");

        var badCount = valid.ToArray();
        badCount[0] = 5;
        ExpectDataLoss(reused, Segmented(badCount), ref old);
        Expect(old is null, "malformed object headers invalidate too");

        var encodedNull = SharpPackSerializer.Serialize<Reading>(null, stock.Context);
        var nullPayload = new ReadOnlySequence<byte>(encodedNull);
        reused.Read(validBytes, ref old);
        reused.Read(nullPayload, ref old, nullable: true);
        Expect(old is null, "an allowed null explicitly replaces the target");
        reused.Read(validBytes, ref old);
        ExpectDataLoss(reused, nullPayload, ref old);
        Expect(old is null, "a required non-null element fails without republishing");
    }

    private static void TestConstructorReplacement(IRpcCodec<ConstructorReading> codec)
    {
        var bytes = new ReadOnlySequence<byte>(Encode(codec, new ConstructorReading(42)));
        ConstructorReading? slot = new(5);
        var old = slot;
        var pack = (SharpPackRpcCodec<ConstructorReading>)codec;
        var consumed = SharpPackSerializer.Deserialize(in bytes, ref slot, pack.Context);
        Expect(consumed == bytes.Length && slot?.Id == 42 && !ReferenceEquals(old, slot),
            "SharpPack ref is in/out; immutable/constructor-bound shape replaces storage, not a reuse guarantee");
    }

    private static string? TestGeneratedSharpLinkSidecarReplacement()
    {
        using var scope = new SharpPackRpcCodecAdapter().CreateScope();
        SharpLink.Generated.__SharpLinkGeneratedSharpPackIntegration.Configure(scope);
        var codec = (SharpPackRpcCodec<SidecarReading>)scope.CreateCodec<SidecarReading>();
        SidecarReading? existing = new() { Id = 17, Samples = [4, 7] };
        var prior = existing;
        var payload = new ReadOnlySequence<byte>(Encode(codec, new SidecarReading { Id = 99, Samples = [99, 111] }));
        var consumed = SharpPackSerializer.Deserialize(in payload, ref existing, codec.Context);
        Expect(consumed == payload.Length && existing?.Id == 99 && existing.Samples?[0] == 99 &&
            prior.Id == 17 && !ReferenceEquals(prior, existing) && !ReferenceEquals(prior.Samples, existing.Samples),
            "the real SharpLink sidecar must replace both root and nested collection under raw ref");
        return codec.Context.GetFormatter<SidecarReading>().GetType().FullName;
    }

    private static void TestIndependentScratchSlots(IRpcCodec<Reading> stock, ExclusiveReadingDecoder reused)
    {
        var encoded = Enumerable.Range(1, 8)
            .Select(index => new ReadOnlySequence<byte>(Encode(stock, Make(index, 16))))
            .ToArray();
        var retained = new Reading?[encoded.Length];
        Parallel.For(0, encoded.Length, index =>
        {
            Reading? slot = null;
            reused.Read(encoded[index], ref slot);
            var assigned = slot;
            for (int i = 0; i < 1000; i++)
            {
                reused.Read(encoded[index], ref slot);
                Expect(ReferenceEquals(assigned, slot) && slot?.Samples?[0] == index + 1,
                    "independent caller slots must stay isolated under a shared frozen context");
            }

            retained[index] = slot;
        });
        Expect(retained.Distinct(ReferenceEqualityComparer.Instance).Count() == encoded.Length,
            "independent slots must not share top-level targets");
        Expect(retained.Select(static reading => reading!.Samples).Distinct(ReferenceEqualityComparer.Instance).Count() == encoded.Length,
            "independent slots must not share nested list storage");
    }

    private static void TestCollectibleCodecGraph()
    {
        var weak = ExerciseCollectibleCopy();
        for (var i = 0; i < 10 && weak.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }

        Expect(!weak.IsAlive, "released explicit decoder, slots and formatter graph must not pin a collectible ALC");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference ExerciseCollectibleCopy()
    {
        var load = new AssemblyLoadContext("SharpPack-exclusive-ref-ALC", isCollectible: true);
        var weak = new WeakReference(load);
        var copy = load.LoadFromAssemblyPath(typeof(Program).Assembly.Location);
        var type = copy.GetType(typeof(Program).FullName!, throwOnError: true)!;
        var proof = type.GetMethod(nameof(ExerciseCollectibleCodec), BindingFlags.NonPublic | BindingFlags.Static)!;
        _ = proof.Invoke(null, null);
        load.Unload();
        return weak;
    }

    // Executed in the collectible copy, not in the default ALC. Explicit codec factories
    // and typed scratch are scoped to this short-lived owner and dropped before unload.
    private static void ExerciseCollectibleCodec()
    {
        Expect(typeof(Reading).IsCollectible, "fixture must execute with a collectible model");
        using var scope = new SharpPackRpcCodecAdapter().CreateScope();
        var codec = scope.CreateCodec<Reading>();
        var reuse = new ExclusiveReadingDecoder();
        var bytes = new ReadOnlySequence<byte>(Encode(codec, Make(12, 16)));
        Reading? slot = null;
        reuse.Read(bytes, ref slot);
        var first = slot;
        reuse.Read(bytes, ref slot);
        Expect(first is { Id: 12 } && ReferenceEquals(first, slot), "collectible model must actually reuse through its context");
    }

    private static async Task TestOrdinaryStreamOwnsPublishedValues(IRpcCodec<Reading> codec)
    {
        // Both payloads are already queued before the first consumer reads. One reusable DTO
        // here would corrupt an ordinary IAsyncEnumerable<T> even without any caller stashing.
        var dispatcher = PooledAsyncStreamDispatcher<Reading>.Rent(CancellationToken.None, codec);
        try
        {
            await dispatcher.DispatchAsync(new ReadOnlySequence<byte>(Encode(codec, Make(1, 16, "first"))));
            await dispatcher.DispatchAsync(new ReadOnlySequence<byte>(Encode(codec, Make(2, 16, "second"))));
            dispatcher.Complete(null);
            var enumerator = dispatcher.GetAsyncEnumerator();
            Expect(await enumerator.MoveNextAsync() && enumerator.Current.Id == 1, "first queued value survives prefetch");
            var retainedFirst = enumerator.Current;
            Expect(await enumerator.MoveNextAsync() && enumerator.Current.Id == 2, "second queued value matches");
            Expect(!ReferenceEquals(retainedFirst, enumerator.Current) && retainedFirst.Samples![0] == 1,
                "queue items own different mutable graphs");
            Expect(!await enumerator.MoveNextAsync(), "stream completes normally");
            await enumerator.DisposeAsync();
            Expect(retainedFirst.Id == 1 && retainedFirst.Tag == "first" && retainedFirst.Samples![0] == 1,
                "legacy caller-owned item remains valid even after disposal");
        }
        catch
        {
            dispatcher.Complete(null);
            await dispatcher.DisposeAsync();
            throw;
        }
    }

    private static void Benchmarks(
        IRpcCodec<Reading> stock, IRpcCodec<ReadingV1> v1, IRpcCodec<Reading> customFresh,
        ExclusiveReadingDecoder reused, int ops)
    {
        BenchmarkCell("primitive", null, null);
        BenchmarkCell("small-list-16", 16, null);
        BenchmarkCell("medium-list-256", 256, null);
        BenchmarkCell("segmented-list-256", 256, null, fragmented: true);
        BenchmarkCell("list-with-tag-256", 256, "batch-é-🌿");
        BenchmarkCell("oversized-list-2048", 2048, null);
        BenchmarkCell("alternating-v1-v2-list-16", 16, null, alternateV1: true);

        void BenchmarkCell(string name, int? size, string? tag, bool alternateV1 = false, bool fragmented = false)
        {
            var left = Make(13, size, tag);
            var right = Make(43, alternateV1 ? null : size, tag);
            var bytesA = Encode(stock, left);
            var bytesB = alternateV1 ? Encode(v1, new ReadingV1 { Id = right.Id, Stamp = right.Stamp }) : Encode(stock, right);
            var a = fragmented ? Segmented(bytesA) : new ReadOnlySequence<byte>(bytesA);
            var b = fragmented ? Segmented(bytesB) : new ReadOnlySequence<byte>(bytesB);
            var expected = Checksum(left) * ((ops + 1L) / 2) + Checksum(right) * (ops / 2L);

            // Each measurement recreates one caller-owned warm slot. Alternated order,
            // AA baseline observation and deliberate-positive allocation are raw controls.
            foreach ((int round, MetricMode[] modes) in new[]
            {
                (1, new[] { MetricMode.Stock, MetricMode.SameFormatterFresh, MetricMode.Reused }),
                (2, new[] { MetricMode.Reused, MetricMode.SameFormatterFresh, MetricMode.Stock }),
                (3, new[] { MetricMode.Stock, MetricMode.Reused, MetricMode.SameFormatterFresh }),
                (4, new[] { MetricMode.SameFormatterFresh, MetricMode.Reused, MetricMode.Stock }),
                (5, new[] { MetricMode.Empty, MetricMode.Positive })
            })
            {
                foreach (var mode in modes)
                {
                    Reading? holder = null;
                    var guard = mode is MetricMode.Empty or MetricMode.Positive;
                    _ = Loop(2_048, mode, stock, customFresh, reused, a, b, ref holder, Checksum(left), Checksum(right));
                    var processBefore = GC.GetTotalAllocatedBytes(precise: true);
                    var threadBefore = GC.GetAllocatedBytesForCurrentThread();
                    var value = Loop(ops, mode, stock, customFresh, reused, a, b, ref holder, Checksum(left), Checksum(right));
                    var threadBytes = GC.GetAllocatedBytesForCurrentThread() - threadBefore;
                    var processBytes = GC.GetTotalAllocatedBytes(precise: true) - processBefore;
                    Expect(value == expected, "benchmark wrong checksum");
                    if (guard)
                        Expect(threadBytes == (mode == MetricMode.Positive ? 64L * ops : 0L), "thread control is invalid");
                    Console.WriteLine(JsonSerializer.Serialize(new
                    {
                        kind = "allocation",
                        name,
                        mode = mode.ToString(),
                        round,
                        ops,
                        checksum = value,
                        processBytes,
                        threadBytes,
                        sequenceBytesA = a.Length,
                        sequenceBytesB = b.Length,
                        lastListCapacity = holder?.Samples?.Capacity
                    }));
                }
            }
        }
    }

    private static void MeasureValueShape(IRpcCodecAdapterScope stockScope, int count)
    {
        var codec = (SharpPackRpcCodec<ValueReading>)stockScope.CreateCodec<ValueReading>();
        var bytes = new ReadOnlySequence<byte>(Encode(codec, new ValueReading { Id = 13, Stamp = 43 }));
        foreach (bool byRef in new[] { false, true, true, false })
        {
            _ = LoopValue(2_048, byRef, bytes, codec);
            var processBefore = GC.GetTotalAllocatedBytes(precise: true);
            var threadBefore = GC.GetAllocatedBytesForCurrentThread();
            var value = LoopValue(count, byRef, bytes, codec);
            var threadBytes = GC.GetAllocatedBytesForCurrentThread() - threadBefore;
            var processBytes = GC.GetTotalAllocatedBytes(precise: true) - processBefore;
            Expect(value == 56L * count, "value DTO must decode without boxing the checksum");
            Console.WriteLine(JsonSerializer.Serialize(new { kind = "value-shape", byRef, count, processBytes, threadBytes }));
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long LoopValue(
        int count, bool byRef, in ReadOnlySequence<byte> bytes, SharpPackRpcCodec<ValueReading> codec)
    {
        long check = 0;
        ValueReading slot = default;
        for (int i = 0; i < count; i++)
        {
            if (byRef)
            {
                if (SharpPackSerializer.Deserialize(in bytes, ref slot, codec.Context) != bytes.Length)
                    throw new InvalidOperationException("value payload failed the exact-length check");
            }
            else
            {
                slot = codec.Deserialize(bytes);
            }

            check += slot.Id + slot.Stamp;
        }

        return check;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long Loop(
        int count, MetricMode mode, IRpcCodec<Reading> stock, IRpcCodec<Reading> fresh, ExclusiveReadingDecoder reused,
        in ReadOnlySequence<byte> a, in ReadOnlySequence<byte> b, scoped ref Reading? holder, long expectedA, long expectedB)
    {
        long check = 0;
        for (var i = 0; i < count; i++)
        {
            if (mode is MetricMode.Empty or MetricMode.Positive)
            {
                if (mode == MetricMode.Positive)
                    GC.KeepAlive(AllocateControl());
                check += (i & 1) == 0 ? expectedA : expectedB;
                continue;
            }

            ref readonly var bytes = ref ((i & 1) == 0 ? ref a : ref b);
            switch (mode)
            {
                case MetricMode.Stock: holder = stock.Deserialize(bytes); break;
                case MetricMode.SameFormatterFresh: holder = fresh.Deserialize(bytes); break;
                case MetricMode.Reused: reused.Read(bytes, ref holder); break;
            }

            check += Checksum(holder!);
        }

        return check;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static byte[] AllocateControl() => new byte[37];

    private static long Checksum(Reading value) => value.Id + value.Stamp + (value.Tag?.Length ?? 0) +
        (value.Samples is { Count: > 0 } samples ? samples.Count + samples[0] + samples[^1] : 0);

    private static Reading Make(int id, int? count, string? tag = null) => new()
    {
        Id = id,
        Stamp = 100_000L + id,
        Samples = count is { } n ? Enumerable.Range(id, n).ToList() : null,
        Tag = tag
    };

    private static byte[] Encode<T>(IRpcCodec<T> codec, T value)
    {
        var buffer = new ArrayBufferWriter<byte>();
        codec.Serialize(in value, buffer);
        return buffer.WrittenSpan.ToArray();
    }

    private static bool SameValue(Reading? a, Reading? b) =>
        a is null || b is null ? ReferenceEquals(a, b) :
        a.Id == b.Id && a.Stamp == b.Stamp && a.Tag == b.Tag &&
        (a.Samples is null || b.Samples is null
            ? ReferenceEquals(a.Samples, b.Samples)
            : a.Samples.SequenceEqual(b.Samples));

    private static void ExpectDataLoss(ExclusiveReadingDecoder decoder, in ReadOnlySequence<byte> bytes, ref Reading? slot)
    {
        try
        {
            decoder.Read(bytes, ref slot);
        }
        catch (SharpLinkException ex) when (ex.Code == SharpLinkErrorCode.DataLoss)
        {
            return;
        }

        throw new InvalidOperationException("expected DataLoss");
    }

    private static void Expect(bool condition, string text)
    {
        if (!condition)
            throw new InvalidOperationException(text);
    }

    private static ReadOnlySequence<byte> Segmented(byte[] bytes)
    {
        if (bytes.Length <= 2)
            return new ReadOnlySequence<byte>(bytes);
        var first = new Segment(bytes.AsMemory(0, 2));
        var second = first.Append(bytes.AsMemory(2, (bytes.Length - 2) / 2));
        var last = second.Append(bytes.AsMemory(2 + (bytes.Length - 2) / 2));
        return new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);
    }

    private sealed class Segment : ReadOnlySequenceSegment<byte>
    {
        internal Segment(ReadOnlyMemory<byte> bytes) => Memory = bytes;
        internal Segment Append(ReadOnlyMemory<byte> bytes)
        {
            var next = new Segment(bytes) { RunningIndex = RunningIndex + Memory.Length };
            Next = next;
            return next;
        }
    }

    private enum MetricMode { Stock, SameFormatterFresh, Reused, Empty, Positive }
}
