using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;
using SharpLink.Abstractions;
using SharpLink.Runtime;
using SharpLink.Sdk;

namespace SharpLink.Benchmarks;

// Copied into fresh baseline/candidate benchmark worktrees only. Six actual
// generated closed pools (three distinct stubs x two result types), not a
// model of the generated owner. Do not inspect private CLR builder caches.
internal static class GeneratedOwnerPoolProbe
{
    private const int LivePerPool = 96;
    private const int RetainedPerPool = 64;
    private static readonly AsyncLocal<object?> Ambient = new();

    internal static void Run(string output)
    {
        using var context = new SharpLinkRuntimeContextBuilder().Build();
        var contracts = new[] { typeof(IC03PoolA), typeof(IC03PoolB), typeof(IC03PoolC) };
        var probes = contracts.SelectMany(contract => new IPoolProbe[]
        {
            new PoolProbe<int>(contract, context.Codecs, 37),
            new PoolProbe<long>(contract, context.Codecs, 83L)
        }).ToArray();

        foreach (var probe in probes)
            probe.Initialize();
        var cold = GC.GetTotalMemory(true);
        foreach (var probe in probes)
            Warm(probe);
        var hasOwner = probes.All(probe => probe.HasOwner);
        if (!hasOwner && probes.Any(probe => probe.HasOwner))
            throw new InvalidOperationException("Mixed emitted pool implementations.");

        var before = GC.GetTotalMemory(true);
        var (peak, references) = Saturate(probes, LivePerPool, neutral: true);
        var neutralCensus = probes.Select(probe => probe.Census()).ToArray();
        VerifyCensus(neutralCensus);
        VerifyCollected(references);
        var neutralReferenceCount = references.Length;
        references = [];
        var neutralDrained = GC.GetTotalMemory(true);
        // Rent exactly the retained capacity under unique non-neutral request
        // contexts, then again under neutral, without replacing the warmed pool.
        var (_, fallbackReferences) = Saturate(probes, RetainedPerPool, neutral: false);
        VerifyCollected(fallbackReferences);
        var fallbackReferenceCount = fallbackReferences.Length;
        fallbackReferences = [];
        var (_, finalReferences) = Saturate(probes, RetainedPerPool, neutral: true);
        VerifyCollected(finalReferences);
        var finalReferenceCount = finalReferences.Length;
        finalReferences = [];
        var census = probes.Select(probe => probe.Census()).ToArray();
        VerifyCensus(census);
        var totalWeakReferences = neutralReferenceCount + fallbackReferenceCount + finalReferenceCount;
        const int alive = 0;
        var after = GC.GetTotalMemory(true);
        // The shallow census includes the private owner plus its cached bound
        // Action, and each static slot array; process heap is approximate and
        // includes runtime/JIT/probe structures. One static callback per closed
        // pool is not included in SelectedOwnerAndSlotsBytes.
        var report = new
        {
            Status = "GENERATED_POOL_CENSUS_VALID",
            Runtime = RuntimeInformation.FrameworkDescription,
            ClosedPools = probes.Length,
            LivePerPool,
            PeakLiveRequests = probes.Length * LivePerPool,
            PrivateOwnerPoolPresent = hasOwner,
            RetainedOwners = hasOwner ? census.Sum(row => row.Retained) : (int?)null,
            SelectedOwnerAndSlotsBytes = hasOwner ? census.Sum(row => row.SelectedBytes) : (long?)null,
            RequestWeakReferences = totalWeakReferences,
            RequestReferencesAliveAfterDrain = alive,
            HeapCold = cold,
            HeapBefore = before,
            HeapPeak = peak,
            HeapAfterNeutralDrain = neutralDrained,
            WarmNeutralPools = neutralCensus,
            ArmedBuilders = census.Sum(row => row.ArmedBuilders),
            CachedFallbackDelegates = census.Sum(row => row.CachedFallbackDelegates),
            CompletedOverflowBuilders = census.Sum(row => row.CompletedOverflowBuilders),
            HeapAfterDrain = after,
            ApproximateRetainedHeapDelta = after - before,
            Pools = census,
            Note = "Actual generated helpers. SelectedBytes covers measured constructor/slot-array allocations, excludes the persistent builder and lazily cached delegate; measured start-byte histogram includes actual cold owner+builder registration. GC heap is approximate process live heap; cold/warm/neutral-drain/mixed-drain are separate snapshots."
        };
        File.WriteAllText(output, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine(output);
        GC.KeepAlive(probes);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Warm(IPoolProbe probe)
    {
        for (var i = 0; i < 32; i++)
        {
            var work = probe.Start(1, neutral: true);
            work.Complete();
        }
        probe.MeasureSelectedSizes();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (long Peak, WeakReference[] References) Saturate(IPoolProbe[] probes, int count, bool neutral)
    {
        var batches = probes.Select(probe => probe.Start(count, neutral)).ToArray();
        var peak = GC.GetTotalMemory(true);
        var references = batches.SelectMany(batch => batch.Complete()).ToArray();
        return (peak, references);
    }

    private static void VerifyCollected(WeakReference[] references)
    {
        for (var i = 0; i < 8 && references.Any(reference => reference.IsAlive); i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
        if (references.Any(reference => reference.IsAlive))
            throw new InvalidOperationException("Drained owner or overflow builder rooted a request.");
    }

    private static void VerifyCensus(PoolCensus[] census)
    {
        if (census.Any(row => row.Retained != RetainedPerPool || row.Cleared != RetainedPerPool ||
            (row.PersistentBuilder && (row.ArmedBuilders != RetainedPerPool ||
                row.CompletedOverflowBuilders != LivePerPool - RetainedPerPool))))
            throw new InvalidOperationException("Incorrect retained or completed-overflow owner census.");
    }

    private sealed record PoolCensus(string Contract, string ResultType, bool PrivateOwner,
        int Retained, int Cleared, long OwnerAndCachedDelegateBytes, long SlotsArrayBytes, long SelectedBytes,
        bool PersistentBuilder, int ArmedBuilders, int CachedFallbackDelegates,
        int CompletedOverflowBuilders, long[] NeutralStartBytes, long[] NonNeutralStartBytes);
    private interface IPoolProbe
    {
        bool HasOwner { get; }
        void Initialize();
        void MeasureSelectedSizes();
        Batch Start(int count, bool neutral);
        PoolCensus Census();
    }
    private sealed record Batch(Func<WeakReference[]> Complete);
    private delegate ValueTask WriteResult<T>(ValueTask<T> task, IRpcCodec<T> codec,
        IBufferWriter<byte> output, bool responseNullable);

    private sealed class PoolProbe<T> : IPoolProbe where T : unmanaged
    {
        private readonly Type _contract;
        private readonly T _value;
        private readonly WriteResult<T> _write;
        private readonly Type? _ownerType;
        private long _ownerBytes;
        private long _arrayBytes;
        private FieldInfo? _armed;
        private FieldInfo? _builder;
        private int _completedOverflow;
        private long[] _neutralStartBytes = [];
        private long[] _nonNeutralStartBytes = [];

        internal PoolProbe(Type contract, IRpcCodecProvider codecs, T value)
        {
            (_contract, _value) = (contract, value);
            var locator = contract.Assembly.GetCustomAttribute<SharpLinkGeneratedAssemblyManifestAttribute>()!;
            var manifest = (ISharpLinkGeneratedAssemblyManifest)Activator.CreateInstance(locator.ManifestType)!;
            var stub = manifest.Contracts.Single(item => item.ContractType == contract).StubFactory(codecs);
            var pool = stub.GetType().GetNestedType("__UnaryResultPool`1", BindingFlags.NonPublic)!
                .MakeGenericType(typeof(T));
            if (!(bool)pool.GetField("Enabled", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!)
                throw new InvalidOperationException("Expected noncollectible generated result pool.");
            _write = pool.GetMethod("WriteAsync", BindingFlags.Static | BindingFlags.NonPublic)!
                .CreateDelegate<WriteResult<T>>();
            _ownerType = pool.GetNestedType("Owner", BindingFlags.NonPublic);
            if (_ownerType?.ContainsGenericParameters == true)
                _ownerType = _ownerType.MakeGenericType(typeof(T));
        }

        public bool HasOwner => _ownerType is not null;

        public void Initialize()
        {
            var owner = _ownerType ?? throw new InvalidOperationException("Expected generated private owner in both arms.");
            _armed = owner.GetField("_builderArmed", BindingFlags.NonPublic | BindingFlags.Instance);
            _builder = owner.GetField("_builder", BindingFlags.NonPublic | BindingFlags.Instance);
            var neutralField = owner.GetField("s_neutralContext", BindingFlags.NonPublic | BindingFlags.Static);
            if (neutralField is not null)
            {
                var neutral = ExecutionContext.Capture();
                if (neutral is null || !SpinWait.SpinUntil(() => ReferenceEquals(neutralField.GetValue(null), neutral),
                        TimeSpan.FromSeconds(5)))
                    throw new InvalidOperationException("Neutral context never initialized.");
            }
            _ = owner.GetField("Slots", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null);
        }

        public void MeasureSelectedSizes()
        {
            if (_ownerType is null) return;
            var ctor = _ownerType.GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic,
                null, Type.EmptyTypes, null)!;
            var createOwner = new DynamicMethod("CreateOwner", typeof(object), Type.EmptyTypes, _ownerType, true);
            var il = createOwner.GetILGenerator();
            il.Emit(OpCodes.Newobj, ctor);
            il.Emit(OpCodes.Ret);
            var createArray = new DynamicMethod("CreateSlots", typeof(object), Type.EmptyTypes, _ownerType, true);
            il = createArray.GetILGenerator();
            il.Emit(OpCodes.Ldc_I4, RetainedPerPool);
            il.Emit(OpCodes.Newarr, _ownerType);
            il.Emit(OpCodes.Ret);
            _ownerBytes = Measure(createOwner.CreateDelegate<Func<object>>());
            _arrayBytes = Measure(createArray.CreateDelegate<Func<object>>());
        }

        private static long Measure(Func<object> make)
        {
            var keep = new object[1024];
            for (var i = 0; i < 32; i++) keep[i] = make();
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < keep.Length; i++) keep[i] = make();
            var total = GC.GetAllocatedBytesForCurrentThread() - before;
            GC.KeepAlive(keep);
            if (total <= 0 || total % keep.Length != 0)
                throw new InvalidOperationException("Inexact selected-object size measurement.");
            return total / keep.Length;
        }

        public Batch Start(int count, bool neutral)
        {
            var inputs = new Source<T>[count];
            var codecs = new Codec<T>[count];
            var writers = new ArrayBufferWriter<byte>[count];
            var outputs = new ValueTask[count];
            var references = new List<WeakReference>(count * 5);
            var startBytes = new long[count];
            var builderTasks = new Task?[count];
            for (var i = 0; i < count; i++)
            {
                var marker = neutral ? null : new object();
                Ambient.Value = marker;
                try
                {
                    inputs[i] = new Source<T>();
                    codecs[i] = new Codec<T>(marker);
                    writers[i] = new ArrayBufferWriter<byte>();
                    if (marker is not null) references.Add(new WeakReference(marker));
                    references.AddRange(new WeakReference[] { new(inputs[i]), new(codecs[i]), new(writers[i]) });
                    var before = GC.GetAllocatedBytesForCurrentThread();
                    outputs[i] = _write(inputs[i].Task, codecs[i], writers[i], false);
                    startBytes[i] = GC.GetAllocatedBytesForCurrentThread() - before;
                    if (_armed is not null && neutral)
                        builderTasks[i] = inputs[i].State as Task ??
                            throw new InvalidOperationException("Actual neutral builder was not registered.");
                    if (inputs[i].Registrations != 1 || outputs[i].IsCompleted)
                        throw new InvalidOperationException("Original handler did not really suspend.");
                }
                finally { Ambient.Value = null; }
            }
            if (count == LivePerPool && neutral) _neutralStartBytes = startBytes;
            if (count == RetainedPerPool && !neutral) _nonNeutralStartBytes = startBytes;
            return new Batch(() =>
            {
                for (var i = count - 1; i >= 0; i--)
                    inputs[i].Complete(_value);
                for (var i = 0; i < count; i++)
                {
                    outputs[i].GetAwaiter().GetResult();
                    if (inputs[i].Consumptions != 1 || codecs[i].Calls != 1 ||
                        !EqualityComparer<T>.Default.Equals(MemoryMarshal.Read<T>(writers[i].WrittenSpan), _value))
                        throw new InvalidOperationException("Generated result lifetime/value mismatch.");
                }
                if (count == LivePerPool && neutral && _armed is not null)
                {
                    if (builderTasks.Distinct(ReferenceEqualityComparer.Instance).Count() != count)
                        throw new InvalidOperationException("Duplicate live builder task.");
                    _completedOverflow = builderTasks.Count(task => task!.IsCompletedSuccessfully);
                    foreach (var task in builderTasks.Where(task => task!.IsCompletedSuccessfully))
                        references.Add(new WeakReference(task!));
                }
                return references.ToArray();
            });
        }

        public PoolCensus Census()
        {
            if (_ownerType is null)
                throw new InvalidOperationException("Expected private owner in both arms.");
            var array = (Array)_ownerType.GetField("Slots", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
            if (array.Length != RetainedPerPool)
                throw new InvalidOperationException("Unexpected slot array capacity.");
            var owners = array.Cast<object?>().Where(owner => owner is not null).Cast<object>().ToArray();
            if (owners.Distinct(ReferenceEqualityComparer.Instance).Count() != owners.Length)
                throw new InvalidOperationException("Duplicate retained generated owner.");
            var cleared = 0;
            var armed = 0;
            var delegates = 0;
            foreach (var owner in owners)
            {
                object? Field(string name) => _ownerType.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(owner);
                if (Field("_context") is not null || Field("_codec") is not null || Field("_output") is not null ||
                    !Equals(Field("_task"), default(ValueTask<T>)))
                    throw new InvalidOperationException("Retained generated owner holds a request.");
                if (_armed is not null)
                {
                    if (_armed.GetValue(owner) is true)
                    {
                        var task = ((AsyncTaskMethodBuilder)_builder!.GetValue(owner)!).Task;
                        if (task.IsCompleted)
                            throw new InvalidOperationException("Retained builder prematurely completed.");
                        armed++;
                    }
                    if (Field("_resumeFallback") is not null)
                        delegates++;
                }
                cleared++;
            }
            return new(_contract.FullName!, typeof(T).FullName!, true, owners.Length, cleared,
                _ownerBytes, _arrayBytes, owners.Length * _ownerBytes + _arrayBytes, _armed is not null,
                armed, delegates, _completedOverflow, _neutralStartBytes, _nonNeutralStartBytes);
        }
    }

    private sealed class Source<T> : IValueTaskSource<T>
    {
        private ManualResetValueTaskSourceCore<T> _core;
        internal ValueTask<T> Task => new(this, _core.Version);
        internal int Registrations { get; private set; }
        internal int Consumptions { get; private set; }
        internal object? State { get; private set; }
        internal void Complete(T value) => _core.SetResult(value);
        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);
        public T GetResult(short token) { Consumptions++; return _core.GetResult(token); }
        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            Registrations++;
            State = state;
            _core.OnCompleted(continuation, state, token, flags);
        }
    }

    private sealed class Codec<T>(object? marker) : IRpcCodec<T> where T : unmanaged
    {
        internal int Calls { get; private set; }
        public void Serialize(in T value, IBufferWriter<byte> buffer)
        {
            if (!ReferenceEquals(Ambient.Value, marker))
                throw new InvalidOperationException("Wrong result context.");
            Calls++;
            var size = Unsafe.SizeOf<T>();
            MemoryMarshal.Write(buffer.GetSpan(size), in value);
            buffer.Advance(size);
        }
        public T Deserialize(in ReadOnlySequence<byte> buffer) => throw new NotSupportedException();
    }
}

[RpcContract]
public interface IC03PoolA : IService
{
    [NonCancellable] ValueTask<int> IntAsync();
    [NonCancellable] ValueTask<long> LongAsync();
}

[RpcContract]
public interface IC03PoolB : IService
{
    [NonCancellable] ValueTask<int> IntAsync();
    [NonCancellable] ValueTask<long> LongAsync();
}

[RpcContract]
public interface IC03PoolC : IService
{
    [NonCancellable] ValueTask<int> IntAsync();
    [NonCancellable] ValueTask<long> LongAsync();
}
