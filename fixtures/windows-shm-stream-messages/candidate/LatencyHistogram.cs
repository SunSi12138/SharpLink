using System;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace SharpLink.Benchmarks;

/// <summary>Full positive Int64 stopwatch domain; exact small ticks, then 256 bins per octave.</summary>
internal static class LatencyHistogram
{
    internal const int BucketCount = 56 * 256;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int Index(long ticks)
    {
        if (ticks <= 0)
            throw new InvalidOperationException("nonpositive per-RPC latency");
        if (ticks < 512)
            return (int)ticks;
        var shift = BitOperations.Log2((ulong)ticks) - 8;
        return (shift << 8) + (int)(ticks >> shift);
    }

    internal static Bounds Bucket(int index)
    {
        if (index <= 0 || index >= BucketCount)
            throw new ArgumentOutOfRangeException(nameof(index));
        if (index < 512)
            return new(index, index);
        var shift = (index >> 8) - 1;
        var low = (long)(index - (shift << 8)) << shift;
        return new(low, low + ((1L << shift) - 1));
    }

    internal static void ValidateLayout()
    {
        var previous = 0L;
        for (var i = 1; i < BucketCount; i++)
        {
            var bucket = Bucket(i);
            if (bucket.Low != previous + 1 || Index(bucket.Low) != i || Index(bucket.High) != i)
                throw new InvalidOperationException("histogram boundary mismatch");
            previous = bucket.High;
        }
        if (previous != long.MaxValue)
            throw new InvalidOperationException("histogram domain incomplete");
        var example = new int[BucketCount];
        example[Index(1)] = 50;
        example[Index(513)] = 49;
        example[Index(long.MaxValue)] = 1;
        var summary = Summarize(example, 100);
        if (summary.P50 != new Bounds(1, 1) || summary.P90 != new Bounds(512, 513) || summary.P95 != new Bounds(512, 513) ||
            summary.P99 != new Bounds(512, 513) || summary.P999.High != long.MaxValue)
            throw new InvalidOperationException("histogram quantile self-test failed");
    }

    internal static Summary Summarize(int[] counts, int expected)
    {
        if (counts.Length != BucketCount || counts[0] != 0 || expected <= 0)
            throw new InvalidOperationException("invalid histogram shape");
        long total = 0;
        foreach (var count in counts)
        {
            if (count < 0)
                throw new InvalidOperationException("negative histogram count");
            total += count;
        }
        if (total != expected)
            throw new InvalidOperationException("histogram must account for every RPC");
        return new(expected, Quantile(counts, expected, 50, 100), Quantile(counts, expected, 90, 100), Quantile(counts, expected, 95, 100),
            Quantile(counts, expected, 99, 100), Quantile(counts, expected, 999, 1000));
    }

    private static Bounds Quantile(int[] counts, int total, int numerator, int denominator)
    {
        var rank = ((long)total * numerator + denominator - 1) / denominator;
        long seen = 0;
        for (var i = 1; i < counts.Length; i++)
        {
            seen += counts[i];
            if (seen >= rank)
                return Bucket(i);
        }
        throw new InvalidOperationException("quantile outside histogram");
    }

    internal readonly record struct Bounds(long Low, long High);
    internal readonly record struct Summary(int Count, Bounds P50, Bounds P90, Bounds P95, Bounds P99, Bounds P999);
}
