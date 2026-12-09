using System;
using System.IO;
using System.Runtime.CompilerServices;

namespace SharpLink.Benchmarks;

// One persistent c1 worker records all blocks without an RPC/drain boundary between them.
internal sealed class LatencyBlocks
{
    internal const int BlockCount = 12;
    internal const int DiagnosticBlockCount = 4;
    internal const int SamplesPerBlock = 32_768;
    // Hosted stock 48234769410 ran the three 98,304-RPC raw windows at 4.65–4.72k QPS.
    // Its 393,216-RPC tail needs ~84 s on that guest, beyond the ordinary-worker 65 s watchdog.
    internal const int WatchdogSeconds = 150;
    private readonly int[][] _bins = new int[BlockCount][];
    private readonly int _blockSize;

    internal LatencyBlocks(int blockSize = SamplesPerBlock)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(blockSize);
        _blockSize = blockSize;
        for (var block = 0; block < BlockCount; block++)
        {
            var bins = new int[LatencyHistogram.BucketCount];
            Array.Fill(bins, -1); // Materialize every page, then reset outside any timed window.
            Array.Clear(bins);
            _bins[block] = bins;
        }
    }

    internal int RpcCount => BlockCount * _blockSize;
    internal Recorder StartRecording() => new(_bins, _blockSize);

    internal struct Recorder
    {
        private readonly int[][] _bins;
        private readonly int _blockSize;
        private int[] _active;
        private int _block;
        private int _left;

        internal Recorder(int[][] bins, int blockSize)
        {
            _bins = bins;
            _active = bins[0];
            _blockSize = _left = blockSize;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void Record(long ticks)
        {
            if (_left == 0)
            {
                _active = _bins[++_block];
                _left = _blockSize;
            }
            _active[LatencyHistogram.Index(ticks)]++;
            _left--;
        }
    }

    internal readonly record struct BlockSummary(int Block, bool Scored, LatencyHistogram.Summary Tail);
    internal readonly record struct Result(LatencyHistogram.Summary Scored, BlockSummary[] Blocks);

    internal Result Summarize()
    {
        var blocks = new BlockSummary[BlockCount];
        var merged = new int[LatencyHistogram.BucketCount];
        for (var i = 0; i < BlockCount; i++)
        {
            var counts = _bins[i];
            var scored = i >= DiagnosticBlockCount;
            blocks[i] = new(i + 1, scored, LatencyHistogram.Summarize(counts, _blockSize));
            if (scored)
            {
                for (var j = 0; j < merged.Length; j++)
                    merged[j] += counts[j];
            }
        }
        return new(LatencyHistogram.Summarize(merged, (BlockCount - DiagnosticBlockCount) * _blockSize), blocks);
    }

    // Binary layout: twelve consecutive blocks, each using the original little-endian Int32 bucket layout.
    internal void Save(string path)
    {
        using var raw = new BinaryWriter(File.Create(path));
        foreach (var counts in _bins)
            foreach (var count in counts)
                raw.Write(count);
    }

    internal static void Verify(string path)
    {
        LatencyHistogram.ValidateLayout();
        var fixture = new LatencyBlocks();
        var recorder = fixture.StartRecording();
        for (var block = 0; block < BlockCount; block++)
        {
            // The first four blocks must not leak into the score. In the scored region,
            // one slow block makes merge-then-quantile differ from averaging quantiles.
            var ticks = block < DiagnosticBlockCount ? 2048 : block == DiagnosticBlockCount ? 128 : 32;
            for (var i = 0; i < SamplesPerBlock; i++)
                recorder.Record(ticks);
        }
        var result = fixture.Summarize();
        if (fixture.RpcCount != 393_216 || result.Blocks.Length != 12 || result.Scored.Count != 262_144 ||
            result.Scored.P50.High != 32 || result.Scored.P99.High != 128 || result.Scored.P999.High != 128)
            throw new InvalidOperationException("steady tail merge did not use exactly blocks 5–12");
        for (var i = 0; i < 12; i++)
        {
            var row = result.Blocks[i];
            if (row.Block != i + 1 || row.Scored != (i >= 4) || row.Tail.Count != 32_768 ||
                row.Tail.P99.Low != (i < 4 ? 2048 : i == 4 ? 128 : 32))
                throw new InvalidOperationException("block rollover/accounting mismatch");
        }
        fixture.Save(path);
        Console.WriteLine("tail-blocks: 12 x 32768 recorded, first 4 diagnostic, last 8 merged (262144); P99=128 and P99.9=128 raw ticks");
    }
}
