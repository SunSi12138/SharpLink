namespace SharpLink.Runtime;

// Temporary witness: per-thread counters, joined only after the original physical drain.
internal static class ShmStagePoolWitness
{
    private static readonly string[] Kinds = ["stock-first", "stock-next", "candidate-head", "candidate-next"];
    private static readonly string[] Keys = ["Rents", "FirstHits", "FallbackHits", "Misses", "RentScanSlots",
        "RentScanOver8", "RentScanOver31", "Returns", "ReturnFirst", "ReturnViaScan", "ReturnDrop", "ReturnScanSlots",
        "PhysicalReturns", "CrossThreadReturns", "CrossSlotReturns"];
    private static readonly ConcurrentBag<long[]> Shards = new();
    [ThreadStatic] private static long[]? s_current;
    private static long[] Current
    {
        get
        {
            if (s_current is not null) return s_current;
            var values = new long[Kinds.Length * Keys.Length];
            Shards.Add(values);
            return s_current = values;
        }
    }

    internal static void Rent(int kind, int scanned, bool hit)
    {
        var counts = Current;
        var i = kind * Keys.Length;
        counts[i]++;
        counts[i + (hit ? scanned == 0 ? 1 : 2 : 3)]++;
        counts[i + 4] += scanned;
        if (scanned > 8) counts[i + 5]++;
        if (scanned > 31) counts[i + 6]++;
    }

    internal static void Return(int kind, int scanned, bool retained)
    {
        var counts = Current;
        var i = kind * Keys.Length;
        counts[i + 7]++;
        counts[i + (retained ? scanned == 0 ? 8 : 9 : 10)]++;
        counts[i + 11] += scanned;
    }

    internal static void PhysicalReturn(int kind, int rentThread)
    {
        var counts = Current;
        var i = kind * Keys.Length;
        var thread = Environment.CurrentManagedThreadId;
        var mask = kind == 2 ? 31 : 255;
        counts[i + 12]++;
        if (thread != rentThread) counts[i + 13]++;
        if ((thread & mask) != (rentThread & mask)) counts[i + 14]++;
    }

    internal static long[] Snapshot()
    {
        var result = new long[Kinds.Length * Keys.Length];
        foreach (var row in Shards)
        for (var i = 0; i < result.Length; i++)
            result[i] += Volatile.Read(ref row[i]);
        return result;
    }

    internal static Dictionary<string, Dictionary<string, long>> Since(long[] start)
    {
        var end = Snapshot();
        var rows = new Dictionary<string, Dictionary<string, long>>();
        for (var k = 0; k < Kinds.Length; k++)
        {
            var row = new Dictionary<string, long>();
            for (var j = 0; j < Keys.Length; j++)
            {
                var i = k * Keys.Length + j;
                row[Keys[j]] = end[i] - start[i];
            }
            rows[Kinds[k]] = row;
        }
        return rows;
    }
}
