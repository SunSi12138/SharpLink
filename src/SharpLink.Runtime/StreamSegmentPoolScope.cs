using System.Reflection;
using SegmentPoolIndex = System.Collections.Generic.Dictionary<(System.Type ItemType, int Capacity), object>;

namespace SharpLink.Runtime;

internal readonly record struct StreamSegmentPoolSnapshot(
    int RetainedSegments, long RetainedBytes, long RentHits, bool IsSealed);

/// <summary>
/// Budget shared by the neutral scope and every manifest generation in one runtime context.
/// It never owns a populated index or anything that can pin a collectible assembly.
/// </summary>
internal sealed class StreamSegmentPoolBudget
{
    internal const int MaxRetainedSegments = 256;
    internal const long MaxRetainedBytes = 1024 * 1024;
    private const int MaxEmptyIndexes = 4;
    internal readonly Lock Gate = new();
    private Stack<SegmentPoolIndex>? _emptyIndexes;

    // Access under Gate.
    internal int RetainedSegments;
    internal long RetainedBytes;
    internal long RentHits;
    internal bool IsSealed;

    internal StreamSegmentPoolSnapshot GetSnapshot()
    {
        lock (Gate)
            return new(RetainedSegments, RetainedBytes, RentHits, IsSealed);
    }

    internal SegmentPoolIndex RentIndexUnderGate()
        => _emptyIndexes is not null && _emptyIndexes.TryPop(out var index) ? index : new();

    internal void ReturnIndexUnderGate(SegmentPoolIndex index)
    {
        if (IsSealed)
            return;
        // Clear keys (Type) and values (typed arrays) before a context-owned spare can see it.
        // A generation with no retained segments must not keep an index on the side.
        index.Clear();
        var indexes = _emptyIndexes ??= new(MaxEmptyIndexes);
        if (indexes.Count < MaxEmptyIndexes)
            indexes.Push(index);
    }

    internal void Seal()
    {
        lock (Gate)
        {
            IsSealed = true;
            _emptyIndexes = null;
        }
    }
}

/// <summary>
/// One exact manifest registration (or the context's generation-neutral fallback) owns detached
/// segment storage. Only expansion misses and oversized dispatcher teardown consult this cache.
/// </summary>
internal sealed class StreamSegmentPoolScope(StreamSegmentPoolBudget budget, Assembly? ownerAssembly = null)
{
    internal const int MaxRetainedSegments = 64;

    // Size must match exactly: the dispatcher capacity/credit policy must not change on a hit.
    // Only occupied keys are retained; a stream that only probes an absent key creates no entry.
    private SegmentPoolIndex? _heads;
    private Assembly? _ownerAssembly = ownerAssembly is { IsCollectible: true } ? ownerAssembly : null;
    private int _retainedSegments;
    private long _retainedBytes;
    private long _rentHits;
    private bool _sealed;

    internal PooledAsyncStreamDispatcher<T>.BufferSegment? TryRent<T>(int capacity)
    {
        // A racing publication may turn this apparent miss into a hit next time. Missing
        // a cache hint is harmless and avoids taking the context gate on an empty scope.
        if (Volatile.Read(ref _retainedSegments) == 0)
            return null;
        lock (budget.Gate)
        {
            if (_sealed || budget.IsSealed || _heads is not { } heads)
                return null;
            var key = (typeof(T), capacity);
            if (!heads.TryGetValue(key, out var head))
                return null;
            var segment = (PooledAsyncStreamDispatcher<T>.BufferSegment)head;
            if (segment.FreeNext is { } next)
                heads[key] = next;
            else
                heads.Remove(key);
            segment.FreeNext = null;
            var bytes = RetainedBytes<T>(capacity);
            _retainedSegments--;
            if (_retainedSegments == 0)
            {
                _heads = null;
                budget.ReturnIndexUnderGate(heads);
            }
            _retainedBytes -= bytes;
            _rentHits++;
            budget.RetainedSegments--;
            budget.RetainedBytes -= bytes;
            budget.RentHits++;
            return segment;
        }
    }

    // The caller owns this detached, scrubbed chain. Its unaccepted private tail can
    // simply die; only entries actually published must unlink it from their new owner.
    internal void ReturnPreparedChain<T>(PooledAsyncStreamDispatcher<T>.BufferSegment head)
    {
        var itemType = typeof(T);
        if (Volatile.Read(ref _sealed) || !IsEligible<T>(itemType))
            return;
        lock (budget.Gate)
        {
            if (_sealed || budget.IsSealed)
                return;

            PooledAsyncStreamDispatcher<T>.BufferSegment? pending = head;
            for (var inspected = 0; inspected < MaxRetainedSegments && pending is { } segment; inspected++)
            {
                if (_retainedSegments >= MaxRetainedSegments ||
                    budget.RetainedSegments >= StreamSegmentPoolBudget.MaxRetainedSegments)
                    break;
                pending = segment.FreeNext;
                var capacity = segment.Items.Length;
                var bytes = RetainedBytes<T>(capacity);
                if (bytes > StreamSegmentPoolBudget.MaxRetainedBytes - budget.RetainedBytes)
                    continue;
                var key = (itemType, capacity);
                var heads = _heads ??= budget.RentIndexUnderGate();
                segment.FreeNext = heads.TryGetValue(key, out var previous)
                    ? (PooledAsyncStreamDispatcher<T>.BufferSegment)previous
                    : null;
                heads[key] = segment;
                _retainedSegments++;
                _retainedBytes += bytes;
                budget.RetainedSegments++;
                budget.RetainedBytes += bytes;
            }
        }
    }

    private bool IsEligible<T>(Type itemType)
        => !itemType.IsCollectible ||
           (Volatile.Read(ref _ownerAssembly) is { } owner && ReferenceEquals(CollectibleItemShape<T>.ExclusiveOwner, owner));

    // Once per closed collectible T, not at each large stream return. CLR scopes these
    // closed generic statics to T's loader graph, just like the existing dispatcher pool;
    // we don't add an assembly outside that graph or keep a process-wide Type map.
    private static class CollectibleItemShape<T>
    {
        internal static readonly Assembly? ExclusiveOwner = FindExclusiveOwner();

        private static Assembly? FindExclusiveOwner()
        {
            Assembly? owner = null;
            return TryBindCollectibleOwner(typeof(T), ref owner) ? owner : null;
        }
    }

    // A constructed CLR Type can be collectible even when its defining assembly is not.
    // Never retain a genuinely foreign generation via a nested/array/generic type argument.
    private static bool TryBindCollectibleOwner(Type type, ref Assembly? owner)
    {
        if (!type.IsCollectible)
            return true;
        if (type.HasElementType)
            return TryBindCollectibleOwner(type.GetElementType()!, ref owner);
        if (type.Assembly is { IsCollectible: true } assembly)
        {
            if (owner is not null && !ReferenceEquals(owner, assembly))
                return false;
            owner = assembly;
        }
        if (type.IsConstructedGenericType)
        {
            foreach (var argument in type.GetGenericArguments())
            {
                if (!TryBindCollectibleOwner(argument, ref owner))
                    return false;
            }
        }
        return true;
    }

    // Conservative accounting of per-segment storage, including the node, both array headers
    // and alignment. Scope/budget counts separately bound cache index metadata.
    private static long RetainedBytes<T>(int capacity)
        => ((long)Unsafe.SizeOf<T>() + sizeof(int)) * capacity + 3 * 48;

    internal void Seal()
    {
        lock (budget.Gate)
        {
            if (_sealed)
                return;
            _sealed = true;
            var heads = _heads;
            _heads = null;
            _ownerAssembly = null;
            if (heads is not null)
                budget.ReturnIndexUnderGate(heads);
            budget.RetainedSegments -= _retainedSegments;
            budget.RetainedBytes -= _retainedBytes;
            _retainedSegments = 0;
            _retainedBytes = 0;
        }
    }

    internal StreamSegmentPoolSnapshot GetSnapshot()
    {
        lock (budget.Gate)
            return new(_retainedSegments, _retainedBytes, _rentHits, _sealed || budget.IsSealed);
    }
}
