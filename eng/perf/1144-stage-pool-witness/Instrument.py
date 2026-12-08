import sys
from pathlib import Path

root, arm = Path(sys.argv[1]), sys.argv[2]
transport = root / "src/SharpLink.Runtime/Transport"
pool_path = transport / "SharedMemorySegmentPool.cs"
reader_path = transport / "SharedMemoryPipelines.cs"
pool = pool_path.read_text(encoding="utf-8-sig")
reader = reader_path.read_text(encoding="utf-8-sig")

def one(text, old, new):
    if text.count(old) != 1:
        raise SystemExit("expected one pinned seam, found " + str(text.count(old)) + ": " + old)
    return text.replace(old, new)

pool = one(pool, """    internal T? TryRent()
    {
        var first = Environment.CurrentManagedThreadId & _mask;
        return Interlocked.Exchange(ref _slots[first], null) ?? TryRentOther(first);
    }""", """    internal T? TryRent(int witnessKind = -1)
    {
        var first = Environment.CurrentManagedThreadId & _mask;
        var item = Interlocked.Exchange(ref _slots[first], null);
        var scanned = 0;
        if (item is null) item = TryRentOther(first, out scanned);
        if (witnessKind >= 0) ShmStagePoolWitness.Rent(witnessKind, scanned, item is not null);
        return item;
    }""")
pool = one(pool, "private T? TryRentOther(int first)", "private T? TryRentOther(int first, out int scanned)")
pool = one(pool, """            if (item is not null)
                return item;
        }
        return null;""", """            if (item is not null)
            {
                scanned = offset;
                return item;
            }
        }
        scanned = _slots.Length - 1;
        return null;""")
pool = one(pool, """    internal void Return(T item)
    {
        var first = Environment.CurrentManagedThreadId & _mask;
        if (Interlocked.CompareExchange(ref _slots[first], item, null) is not null)
            ReturnOther(item, first);
    }""", """    internal void Return(T item, int witnessKind = -1)
    {
        var first = Environment.CurrentManagedThreadId & _mask;
        if (Interlocked.CompareExchange(ref _slots[first], item, null) is not null)
            ReturnOther(item, first, witnessKind);
        else if (witnessKind >= 0)
            ShmStagePoolWitness.Return(witnessKind, 0, true);
    }""")
pool = one(pool, "private void ReturnOther(T item, int first)", "private void ReturnOther(T item, int first, int witnessKind)")
pool = one(pool, """                Interlocked.CompareExchange(ref _slots[index], item, null) is null)
                return;
        }""", """                Interlocked.CompareExchange(ref _slots[index], item, null) is null)
            {
                if (witnessKind >= 0) ShmStagePoolWitness.Return(witnessKind, offset, true);
                return;
            }
        }
        if (witnessKind >= 0) ShmStagePoolWitness.Return(witnessKind, _slots.Length - 1, false);""")

kind = "runningIndex == 0 ? 0 : 1" if arm == "A" else "3"
reader = one(reader, """            var segment = SegmentPool.TryRent() ?? new StagingSegment();
            segment.Initialize(capacity, runningIndex);""", """            var kind = """ + kind + """;
            var segment = SegmentPool.TryRent(kind) ?? new StagingSegment();
            segment.WitnessKind = kind;
            segment.WitnessRentThread = Environment.CurrentManagedThreadId;
            segment.Initialize(capacity, runningIndex);""")
reader = one(reader, """        private static void ReturnSegment(StagingSegment segment)
        {
            segment.Release();
            SegmentPool.Return(segment);
        }""", """        private static void ReturnSegment(StagingSegment segment)
        {
            var kind = segment.WitnessKind;
            ShmStagePoolWitness.PhysicalReturn(kind, segment.WitnessRentThread);
            segment.Release();
            SegmentPool.Return(segment, kind);
        }""")
indent = "        " if arm == "A" else "    "
decl = indent + ("private sealed class StagingSegment : ReadOnlySequenceSegment<byte>" if arm == "A" else "private class StagingSegment : ReadOnlySequenceSegment<byte>")
opening = decl + "\n" + indent + "{"
reader = one(reader, opening, opening + "\n" + indent + "    internal int WitnessKind;\n" + indent + "    internal int WitnessRentThread;")
if arm == "B":
    reader = one(reader, "var head = HeadPool.TryRent() ?? new PooledReadBuffer();",
                 "var head = HeadPool.TryRent(2) ?? new PooledReadBuffer();\n            head.WitnessRentThread = Environment.CurrentManagedThreadId;")
    reader = one(reader, "            HeadPool.Return(this);",
                 "            ShmStagePoolWitness.PhysicalReturn(2, WitnessRentThread);\n            HeadPool.Return(this, 2);")
pool_path.write_text(pool, encoding="utf-8", newline="\n")
reader_path.write_text(reader, encoding="utf-8", newline="\n")
