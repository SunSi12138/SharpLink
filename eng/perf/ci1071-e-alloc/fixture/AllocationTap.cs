using System;
using System.Buffers;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Linq;
using System.Threading;

namespace SharpLink.Benchmarks;

// This process observes stock only. EventListener can itself allocate; no
// allocation, CPU or tail number from this fixture qualifies a product.
internal sealed class AllocationTap : EventListener
{
    private const int LargeBytes = 256 * 1024;
    private const int LargeBufferElements = 16 * 1024;
    private const string GcProvider = "Microsoft-Windows-DotNETRuntime";
    private const string PoolProvider = "System.Buffers.ArrayPoolEventSource";

    // EventListener invokes OnEventSourceCreated during its base construction.
    private readonly Entry?[]? _journal = new Entry?[128];
    private int _gcEnabled, _poolEnabled, _gcTicks, _poolAllocations, _written;
    [ThreadStatic] private static bool t_recording;

    internal AllocationTap()
    {
        foreach (var source in EventSource.GetSources())
            Wire(source);
    }

    protected override void OnEventSourceCreated(EventSource source)
    {
        if (_journal is not null) Wire(source);
    }

    private void Wire(EventSource source)
    {
        if (source.Name == GcProvider && Interlocked.Exchange(ref _gcEnabled, 1) == 0)
            EnableEvents(source, EventLevel.Verbose, (EventKeywords)0x1);
        else if (source.Name == PoolProvider && Interlocked.Exchange(ref _poolEnabled, 1) == 0)
            EnableEvents(source, EventLevel.Informational);
    }

    protected override void OnEventWritten(EventWrittenEventArgs e)
    {
        if (_journal is null || t_recording) return;
        if (e.EventSource.Name == GcProvider && e.EventId == 10)
        {
            Interlocked.Increment(ref _gcTicks);
            // AllocationAmount64 is a sampling budget; only ObjectSize
            // describes the actual allocated object.
            var bytes = Number(Field(e, "ObjectSize"));
            if (bytes >= LargeBytes)
                Write(e, "gc-object", bytes, Field(e, "TypeName") as string, 0, 0);
        }
        else if (e.EventSource.Name == PoolProvider && e.EventName == "BufferAllocated")
        {
            Interlocked.Increment(ref _poolAllocations);
            var n = Number(Field(e, "bufferSize"));
            if (n >= LargeBufferElements)
                Write(e, "array-pool", n, null, Number(Field(e, "poolId")), Number(Field(e, "reason")));
        }
    }

    private void Write(EventWrittenEventArgs e, string kind, long size, string? type, long pool, long reason)
    {
        t_recording = true;
        try
        {
            var i = Interlocked.Increment(ref _written) - 1;
            if ((uint)i >= (uint)_journal!.Length) return;
            var arrival = Stopwatch.GetTimestamp();
            // EventPipe dispatches native events asynchronously. Its managed
            // callback stack would describe dispatch, not the allocating code.
            var stack = kind == "array-pool" ? new StackTrace(skipFrames: 2, fNeedFileInfo: false).ToString() : null;
            Volatile.Write(ref _journal[i], new Entry(kind, size, type, pool, reason, e.TimeStamp.ToUniversalTime().Ticks,
                arrival, DateTime.UtcNow.Ticks, stack));
        }
        finally { t_recording = false; }
    }

    private static object? Field(EventWrittenEventArgs e, string wanted)
    {
        if (e.PayloadNames is not { } names || e.Payload is not { } values) return null;
        for (var i = 0; i < names.Count && i < values.Count; i++)
            if (string.Equals(names[i], wanted, StringComparison.OrdinalIgnoreCase)) return values[i];
        return null;
    }

    private static long Number(object? value) => value switch
    {
        int i => i,
        uint i => i,
        long l => l,
        ulong l => unchecked((long)l),
        _ => 0
    };

    internal (bool Pool, bool Gc) PositiveControl()
    {
        var rented = ArrayPool<byte>.Shared.Rent(410000);
        ArrayPool<byte>.Shared.Return(rented);
        var array = new byte[409617];
        array[0] = 1;
        var start = Stopwatch.GetTimestamp();
        bool pool = false, gc = false;
        do
        {
            pool = _journal!.Any(x => x is { Kind: "array-pool", Size: 524288 });
            gc = _journal!.Any(x => x is { Kind: "gc-object", Size: >= 409617 and <= 409681 });
            if (!pool || !gc) Thread.Sleep(30);
        } while ((!pool || !gc) && Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(3));
        GC.KeepAlive(array);
        return (pool, gc);
    }

    internal object Snapshot() => new
    {
        GcProviderEnabled = _gcEnabled != 0,
        ArrayPoolProviderEnabled = _poolEnabled != 0,
        GcAllocationTickCount = Volatile.Read(ref _gcTicks),
        ArrayPoolAllocationCount = Volatile.Read(ref _poolAllocations),
        Overflow = Math.Max(0, Volatile.Read(ref _written) - _journal!.Length),
        Large = _journal!.Where(x => x is not null).ToArray()
    };

    private sealed record Entry(string Kind, long Size, string? AllocatedType, long Pool, long Reason,
        long EventUtcTicks, long ArrivalTicks, long ArrivalUtcTicks, string? SynchronousPoolStack);
}
