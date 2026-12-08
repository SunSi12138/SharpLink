using System;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;

namespace SharpLink.UnitTests.Runtime;

// Evidence-only companion: never replace or mutate runtime state through reflection.
internal sealed class ReadCastCacheAttribution
{
    private const int MaxTableLength = 24582;
    internal const string ModeVariable = "SHARPLINK_READ_CAST_CACHE_DIAGNOSTIC";
    private readonly string _mode;
    private readonly Func<int[]> _read;
    private readonly object _warmValue = new Variant<string>();
    private WeakReference? _context;
    private readonly int[] _full;
    private int[]? _afterGc, _afterRegion, _afterWarmup, _entry, _start, _end;
    private int _beforeThread, _afterThread, _warmCasts;
    private long _warmBytes, _rawBytes;

    private ReadCastCacheAttribution(string mode)
    {
        _mode = mode;
        _read = CreateReadOnlyAccessor();
        WithCovariantCast(_warmValue);
        _full = FillRealTable();
        ReadRegionState();
        ReadWarmupState();
        WarmBeforeReset = Environment.GetEnvironmentVariable("SHARPLINK_READ_CAST_CACHE_AFTER_WARMUP") == "1";
    }

    internal static ReadCastCacheAttribution? FromEnvironment()
    {
        var mode = Environment.GetEnvironmentVariable(ModeVariable);
        if (mode is null) return null;
        if (mode is not ("cold" or "warm" or "positive"))
            throw new InvalidOperationException("Unknown cast-cache diagnostic mode.");
        return new(mode);
    }

    internal bool InjectPositive => _mode == "positive";
    internal bool WarmBeforeReset { get; }
    internal void ArmUnload() => _context = UnloadLoadedAssembly();
    internal void ReadRegionState() => _afterRegion = _read();
    internal void ReadWarmupState() => _afterWarmup = _read();

    internal void ObserveFinalGc()
    {
        // The original blocking collection and finalizer wait run before here.
        // Same bounded setup collections in each arm. No measured window is retried.
        for (var remaining = 3; _context!.IsAlive && remaining > 0; remaining--)
        {
            GC.Collect(2, GCCollectionMode.Forced, blocking: true);
            GC.WaitForPendingFinalizers();
        }
        _afterGc = _read();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal void BeforeCounter()
    {
        _beforeThread = Environment.CurrentManagedThreadId;
        _entry = _read();
        var before = GC.GetAllocatedBytesForCurrentThread();
        // The single intentional difference between cold and warm.
        if (_mode != "cold")
        {
            WithCovariantCast(_warmValue);
            _warmCasts = 1;
        }
        _warmBytes = GC.GetAllocatedBytesForCurrentThread() - before;
        _start = _read();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal void AfterCounter(long raw)
    {
        _end = _read();
        _afterThread = Environment.CurrentManagedThreadId;
        _rawBytes = raw;
    }

    internal string Receipt(long positiveControl)
        => $"READ_CAST_CACHE|mode={_mode}|runtime={Environment.Version}|arch={RuntimeInformation.ProcessArchitecture}" +
           $"|collectibleGone={!_context!.IsAlive}|full={_full.Length}|afterGc={_afterGc?.Length}" +
           $"|afterRegion={_afterRegion?.Length}|afterWarmup={_afterWarmup?.Length}|entry={_entry?.Length}|warmBeforeReset={WarmBeforeReset}" +
           $"|start={_start?.Length}|end={_end?.Length}|raw={_rawBytes}|warm={_warmBytes}|casts={_warmCasts}" +
           $"|warmChanged={!ReferenceEquals(_entry, _start)}|rawChanged={!ReferenceEquals(_start, _end)}" +
           $"|sameResetAsEntry={ReferenceEquals(_afterGc, _entry)}|thread={_beforeThread}|endThread={_afterThread}" +
           $"|existingPositive={positiveControl}";

    private static Func<int[]> CreateReadOnlyAccessor()
    {
        var type = typeof(object).Assembly.GetType("System.Runtime.CompilerServices.CastHelpers", throwOnError: true)!;
        var field = type.GetField("s_table", BindingFlags.Static | BindingFlags.NonPublic)
            ?? throw new MissingFieldException(type.FullName, "s_table");
        var read = new DynamicMethod("ObserveCastTable", typeof(int[]), Type.EmptyTypes, typeof(ReadCastCacheAttribution).Module, true);
        var il = read.GetILGenerator();
        il.Emit(OpCodes.Ldsfld, field);
        il.Emit(OpCodes.Ret);
        var get = (Func<int[]>)read.CreateDelegate(typeof(Func<int[]>));
        GC.KeepAlive(get());
        return get;
    }

    private int[] FillRealTable()
    {
        var types = new[]
        {
            typeof(object), typeof(string), typeof(int), typeof(long), typeof(uint), typeof(short), typeof(byte),
            typeof(sbyte), typeof(char), typeof(float), typeof(double), typeof(decimal), typeof(Guid),
            typeof(DateTime), typeof(TimeSpan), typeof(Uri), typeof(Exception), typeof(Console)
        };
        var variants = new Type[types.Length * types.Length];
        for (var i = 0; i < variants.Length; i++)
            variants[i] = typeof(Tag<,>).MakeGenericType(types[i / types.Length], types[i % types.Length]);
        for (var i = 0; i < 24000; i++)
        {
            var now = _read();
            if (now.Length == MaxTableLength) return now;
            var unique = typeof(Tag<,>).MakeGenericType(variants[i / variants.Length], variants[i % variants.Length]);
            var t = typeof(Variant<>).MakeGenericType(unique);
            WithCovariantCast(Activator.CreateInstance(t)!);
        }
        throw new InvalidOperationException($"Ordinary casts did not grow the cache to {MaxTableLength}; observed {_read().Length}.");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference UnloadLoadedAssembly()
    {
        var context = new AssemblyLoadContext("read-cast-cache-witness", isCollectible: true);
        var asm = context.LoadFromAssemblyPath(typeof(ReadCastCacheAttribution).Assembly.Location);
        var marker = asm.GetType(typeof(ReadCastCacheUnloadMarker).FullName!, throwOnError: true)!;
        if (!marker.IsCollectible) throw new InvalidOperationException("Marker was not loaded into the collectible context.");
        var weak = new WeakReference(context);
        context.Unload();
        return weak;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void WithCovariantCast(object value)
        => GC.KeepAlive((IVariant<object>)value);

    private interface IVariant<out T> where T : class { }
    private sealed class Variant<T> : IVariant<T> where T : class
    {
        public Variant() { }
    }
    private sealed class Tag<T, U> { }
}

internal sealed class ReadCastCacheUnloadMarker { }
