from pathlib import Path


def apply(root: Path) -> None:
    path = root / "test/SharpLink.UnitTests/Runtime/ReadOwnershipPipeReaderLifetimeTests.cs"
    text = path.read_text(encoding="utf-8")

    def replace(old: str, new: str) -> None:
        nonlocal text
        if text.count(old) != 1:
            raise ValueError(f"ambiguous allocation-window anchor: {old!r}")
        text = text.replace(old, new, 1)

    replace(
        """        var markers = diagnostic ? ReadAllocationDiagnostic.Log : null;
        GC.Collect(2, GCCollectionMode.Forced, blocking: true);
        GC.WaitForPendingFinalizers();
""",
        """        var markers = diagnostic ? ReadAllocationDiagnostic.Log : null;
        var cacheLength = OpenCastCacheLength();
        var cacheInitial = cacheLength();
        GC.Collect(2, GCCollectionMode.Forced, blocking: true);
        GC.WaitForPendingFinalizers();
        var cacheAfterCollection = cacheLength();
""",
    )
    replace(
        """        long allocated;
        long positiveBytes;
""",
        """        long allocated;
        long positiveBytes;
        int cacheBeforeRead;
        int cacheAfterRead;
""",
    )
    replace(
        """            var gen2 = GC.CollectionCount(2);
            var before = GC.GetAllocatedBytesForCurrentThread();
""",
        """            var gen2 = GC.CollectionCount(2);
            cacheBeforeRead = cacheLength();
            var before = GC.GetAllocatedBytesForCurrentThread();
""",
    )
    replace(
        """            allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            if (markers is not null)
""",
        """            allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            cacheAfterRead = cacheLength();
            if (markers is not null)
""",
    )
    replace(
        """        Ensure(positiveBytes >= 128, "the independent injected allocation must be visible");
        return allocated;
    }
""",
        """        Ensure(positiveBytes >= 128, "the independent injected allocation must be visible");
        ReadOwnershipProbeProcess.WriteLine(
            $"CAST_CACHE_PHASE|runtime={Environment.Version}|initial={cacheInitial}|after-gc={cacheAfterCollection}" +
            $"|before-read={cacheBeforeRead}|after-read={cacheAfterRead}|bytes={allocated}|positive={positiveBytes}");
        return allocated;
    }

    // Temporary diagnostic: bind and JIT a field/length read before the forced
    // collection. Reading an already-bound static int[] needs no runtime cast.
    private static Func<int> OpenCastCacheLength()
    {
        const System.Reflection.BindingFlags statics =
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic;
        var helpers = typeof(object).Assembly.GetType("System.Runtime.CompilerServices.CastHelpers", throwOnError: true)!;
        var table = helpers.GetField("s_table", statics)
            ?? throw new InvalidOperationException("No .NET CoreCLR cast-cache diagnostic field.");
        var read = new System.Reflection.Emit.DynamicMethod(
            "InspectCastCacheLength", typeof(int), Type.EmptyTypes, typeof(object).Module, skipVisibility: true);
        var il = read.GetILGenerator();
        il.Emit(System.Reflection.Emit.OpCodes.Ldsfld, table);
        il.Emit(System.Reflection.Emit.OpCodes.Ldlen);
        il.Emit(System.Reflection.Emit.OpCodes.Conv_I4);
        il.Emit(System.Reflection.Emit.OpCodes.Ret);
        return (Func<int>)read.CreateDelegate(typeof(Func<int>));
    }
""",
    )
    path.write_text(text, encoding="utf-8")
