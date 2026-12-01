using System;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;

namespace SharpLink.UnitTests.Runtime;

internal static class AllocationAttribution
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int BeginDelegate();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int CheckpointDelegate(int index, long measured, int final);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int EndDelegate();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate ulong ThreadDelegate();

    private static BeginDelegate? _begin;
    private static CheckpointDelegate? _checkpoint;
    private static EndDelegate? _end;
    private static ThreadDelegate? _nativeThread;
    private static int _prepared;
    private static int _selected;
    private static int _region;
    private static string? _test;
    private static int _managedThread;
    private static ulong _caller;
    private static int _gen0;
    private static int _gen1;
    private static int _gen2;
    private static string? _prepareError;
    private static Func<int[]>? _readCastCache;
    private static int[]? _cacheBefore;

    // Called before each original test's setup and unchanged explicit GC.
    internal static void Prepare()
    {
        if (Interlocked.Exchange(ref _prepared, 1) != 0) return;
        var path = Environment.GetEnvironmentVariable("RELAYER_ALLOCATION_PROFILER");
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            var handle = NativeLibrary.Load(path);
            _begin = Marshal.GetDelegateForFunctionPointer<BeginDelegate>(NativeLibrary.GetExport(handle, "BeginAllocationRegion"));
            _checkpoint = Marshal.GetDelegateForFunctionPointer<CheckpointDelegate>(NativeLibrary.GetExport(handle, "CheckpointAllocationRegion"));
            _end = Marshal.GetDelegateForFunctionPointer<EndDelegate>(NativeLibrary.GetExport(handle, "EndAllocationRegion"));
            _nativeThread = Marshal.GetDelegateForFunctionPointer<ThreadDelegate>(NativeLibrary.GetExport(handle, "CurrentAllocationThread"));
            // Read-only generated getter: no reflection invocation or runtime field writes in a window.
            var field = typeof(object).Assembly.GetType("System.Runtime.CompilerServices.CastHelpers")!
                .GetField("s_table", BindingFlags.Static | BindingFlags.NonPublic)!;
            var getter = new DynamicMethod("ReadCastCacheForAttribution", typeof(int[]), Type.EmptyTypes,
                typeof(AllocationAttribution).Module, true);
            var il = getter.GetILGenerator();
            il.Emit(OpCodes.Ldsfld, field);
            il.Emit(OpCodes.Ret);
            _readCastCache = getter.CreateDelegate<Func<int[]>>();
            _ = _readCastCache();
            // Compile delegate transitions and marker helpers before the original GC/warmup.
            // Calling an invalid checkpoint to warm it would poison the native coverage ledger.
            RuntimeHelpers.PrepareDelegate(_begin);
            RuntimeHelpers.PrepareDelegate(_checkpoint);
            RuntimeHelpers.PrepareDelegate(_end);
            RuntimeHelpers.PrepareDelegate(_nativeThread);
            foreach (var method in new[] { nameof(Begin), nameof(Finish), nameof(Complete), nameof(AllocatePositive) })
            {
                RuntimeHelpers.PrepareMethod(typeof(AllocationAttribution)
                    .GetMethod(method, BindingFlags.NonPublic | BindingFlags.Static)!.MethodHandle);
            }
            _ = _nativeThread();
            _ = Environment.CurrentManagedThreadId;
            Thread.SpinWait(1);
            // Serialization and positive-control metadata are warmed outside the original window.
            _ = JsonSerializer.Serialize(new { warmup = true });
            GC.KeepAlive(AllocatePositive());
        }
        catch (Exception exception) { _prepareError = exception.ToString(); }
    }

    // All preparation above is outside the original GC and original 1000 warmup.
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static bool Begin(string test)
    {
        if (_begin is null || _prepareError is not null) return false;
        _region = Interlocked.Increment(ref _selected);
        _test = test;
        _managedThread = Environment.CurrentManagedThreadId;
        _caller = _nativeThread!();
        _gen0 = GC.CollectionCount(0);
        _gen1 = GC.CollectionCount(1);
        _gen2 = GC.CollectionCount(2);
        _cacheBefore = _readCastCache!();
        return _begin() == 1;
    }

    // The first native checkpoint ends before controls, formatting, file output and assertions.
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void Finish(bool active, long measured, int originalGen2Before, int originalGen2After)
    {
        if (!active) return;
        try { Complete(measured, originalGen2Before, originalGen2After); }
        catch (Exception exception)
        {
            // A probe error must not prevent the original test's Ensure assertions.
            Console.Error.WriteLine("Allocation attribution export failed: " + exception);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Complete(long measured, int originalGen2Before, int originalGen2After)
    {
        var endThread = Environment.CurrentManagedThreadId;
        var nativeEndThread = _nativeThread!();
        var gen0After = GC.CollectionCount(0);
        var gen1After = GC.CollectionCount(1);
        var gen2After = GC.CollectionCount(2);
        var cacheAfter = _readCastCache!();
        var firstCheckpoint = _checkpoint!(0, measured, 0);

        var positiveBefore = GC.GetAllocatedBytesForCurrentThread();
        var value = AllocatePositive();
        var positiveBytes = GC.GetAllocatedBytesForCurrentThread() - positiveBefore;
        GC.KeepAlive(value);
        var positiveCheckpoint = _checkpoint(1, positiveBytes, 0);

        var emptyBefore = GC.GetAllocatedBytesForCurrentThread();
        Thread.SpinWait(100_000);
        var emptyBytes = GC.GetAllocatedBytesForCurrentThread() - emptyBefore;
        var emptyCheckpoint = _checkpoint(2, emptyBytes, 1);
        var endStatus = _end!();

        var path = Environment.GetEnvironmentVariable("SHARPLINK_ATTRIBUTION_WINDOW");
        if (string.IsNullOrEmpty(path)) return;
        File.WriteAllText(path + ".region" + _region, JsonSerializer.Serialize(new
        {
            region = _region, test = _test, measured, callerThread = _caller, nativeEndThread,
            managedThread = _managedThread, endThread, originalGen2Before, originalGen2After,
            gen0Before = _gen0, gen0After, gen1Before = _gen1, gen1After,
            gen2Before = _gen2, gen2After, positiveBytes, emptyBytes,
            firstCheckpoint, positiveCheckpoint, emptyCheckpoint, endStatus,
            prepareError = _prepareError,
            runtime = RuntimeInformation.FrameworkDescription,
            architecture = RuntimeInformation.ProcessArchitecture.ToString(),
            serverGC = System.Runtime.GCSettings.IsServerGC,
            latencyMode = System.Runtime.GCSettings.LatencyMode.ToString(),
            gcConfiguration = GC.GetConfigurationVariables(),
            castCache = new
            {
                beforeLength = _cacheBefore!.Length, beforeMask = _cacheBefore[1],
                afterLength = cacheAfter.Length, afterMask = cacheAfter[1],
                identityChanged = !ReferenceEquals(_cacheBefore, cacheAfter),
                afterObjectBytesX64 = 24L + 4L * cacheAfter.Length,
                note = "Read-only snapshots outside the original counter interval; identity alone does not identify the allocating thread."
            },
            note = "index 0 is the native marker envelope around the original counter interval, including marker-boundary work; 1 is an escaping byte[64] positive; 2 is empty. Original assertions execute after export."
        }, new JsonSerializerOptions { WriteIndented = true }));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static object AllocatePositive() => new byte[64];
}

