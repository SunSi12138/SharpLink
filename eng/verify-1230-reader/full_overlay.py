from pathlib import Path

import overlay


def apply(root: Path) -> None:
    overlay.apply(root)
    path = root / "test/SharpLink.UnitTests/Runtime/ReadOwnershipPipeReaderLifetimeTests.cs"
    text = path.read_text(encoding="utf-8")

    def replace(old, new):
        nonlocal text
        if text.count(old) != 1:
            raise ValueError(f"invalid full-context phase anchor {old!r}")
        text = text.replace(old, new, 1)

    replace("var cacheLength = OpenCastCacheLength();", "var readTable = OpenCastCacheTable();")
    replace("var cacheInitial = cacheLength();", "var cacheInitial = readTable().Length;")
    replace("var cacheAfterCollection = cacheLength();", "var cacheAfterCollection = readTable().Length;")
    replace("int cacheBeforeRead;\n        int cacheAfterRead;", "int[] cacheBeforeRead;\n        int[] cacheAfterRead;")
    replace("cacheBeforeRead = cacheLength();", "cacheBeforeRead = readTable();")
    replace("cacheAfterRead = cacheLength();", "cacheAfterRead = readTable();")
    replace(
        """        ReadOwnershipProbeProcess.WriteLine(
            $"CAST_CACHE_PHASE|runtime={Environment.Version}|initial={cacheInitial}|after-gc={cacheAfterCollection}" +
            $"|before-read={cacheBeforeRead}|after-read={cacheAfterRead}|bytes={allocated}|positive={positiveBytes}");
""",
        """        var receipt =
            $"CAST_CACHE_PHASE|runtime={Environment.Version}|initial={cacheInitial}|after-gc={cacheAfterCollection}" +
            $"|before-read={cacheBeforeRead.Length}|after-read={cacheAfterRead.Length}|bytes={allocated}|positive={positiveBytes}" +
            $"|same-table={ReferenceEquals(cacheBeforeRead, cacheAfterRead)}";
        ReadOwnershipProbeProcess.WriteLine(receipt);
        if (Environment.GetEnvironmentVariable("SL_COMBINED_FAST_READER_PHASES") is { } directory)
        {
            var name = Environment.GetEnvironmentVariable(AllocationProbeVariable) ?? "unidentified";
            File.WriteAllText(Path.Combine(directory, $"{name}-{Environment.ProcessId}.txt"), receipt);
        }
""",
    )
    replace("private static Func<int> OpenCastCacheLength()", "private static Func<int[]> OpenCastCacheTable()")
    replace('"InspectCastCacheLength", typeof(int)', '"InspectCastCacheTable", typeof(int[])')
    replace("        il.Emit(System.Reflection.Emit.OpCodes.Ldlen);\n        il.Emit(System.Reflection.Emit.OpCodes.Conv_I4);\n", "")
    replace("return (Func<int>)read.CreateDelegate(typeof(Func<int>));", "return (Func<int[]>)read.CreateDelegate(typeof(Func<int[]>));")
    path.write_text(text, encoding="utf-8")
