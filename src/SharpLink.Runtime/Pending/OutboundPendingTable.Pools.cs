namespace SharpLink.Runtime;

partial class OutboundPendingTable
{
    internal static int CountRetainedOperationsForTests<T>(RpcRequestOperation<T> operation)
        => RpcOperationPool<T>.CountRetainedForTests(operation);

    internal static int TotalRetainedOperationsForTests<T>()
        => RpcOperationPool<T>.TotalRetainedForTests();

    internal static int TotalRetainedPendingCallsForTests
        => PendingCall.TotalRetainedForTests();

    [StructLayout(LayoutKind.Explicit, Size = 64)]
    internal struct PoolCacheLinePad;

    private static class RpcOperationPool<T>
    {
        private const int MaxRetainedOperations = 4096;
        private const int ShardCount = 8;
        private const int ShardMask = ShardCount - 1;
        private const int ShardStackCapacity = (MaxRetainedOperations / ShardCount) - 1;
        private static readonly RetainedShard[] Shards = CreateShards();

        public static RpcRequestOperation<T> Rent()
        {
            var home = Environment.CurrentManagedThreadId & ShardMask;
            return TakeRetained(home) ?? new RpcRequestOperation<T>(Return);
        }

        internal static int CountRetainedForTests(RpcRequestOperation<T> operation)
        {
            var matches = 0;
            foreach (var shard in Shards)
            {
                if (ReferenceEquals(Volatile.Read(ref shard.FastSlot), operation))
                    matches++;
                lock (shard.Gate)
                    matches += shard.CountMatchesUnderGate(operation);
            }
            return matches;
        }

        internal static int TotalRetainedForTests()
        {
            var total = 0;
            foreach (var shard in Shards)
            {
                if (Volatile.Read(ref shard.FastSlot) is not null)
                    total++;
                lock (shard.Gate)
                    total += shard.Count;
            }
            return total;
        }

        private static RpcRequestOperation<T>? TakeRetained(int home)
        {
            var local = Shards[home];
            if (Volatile.Read(ref local.FastSlot) is not null)
            {
                var fast = Interlocked.Exchange(ref local.FastSlot, null);
                if (fast is not null)
                    return fast;
            }

            if (Volatile.Read(ref local.Count) != 0)
            {
                lock (local.Gate)
                {
                    if (local.Count != 0)
                        return local.PopUnderGate();
                }
            }

            var contended = 0;
            for (var offset = 1; offset < ShardCount; offset++)
            {
                var index = (home + offset) & ShardMask;
                var donor = Shards[index];
                if (Volatile.Read(ref donor.FastSlot) is not null)
                {
                    var fast = Interlocked.Exchange(ref donor.FastSlot, null);
                    if (fast is not null)
                        return fast;
                }

                if (Volatile.Read(ref donor.Count) == 0)
                    continue;
                if (!donor.Gate.TryEnter())
                {
                    contended |= 1 << index;
                    continue;
                }

                try
                {
                    if (donor.Count != 0)
                        return donor.PopUnderGate();
                }
                finally
                {
                    donor.Gate.Exit();
                }
            }

            if (contended == 0)
                return null;

            for (var offset = 1; offset < ShardCount; offset++)
            {
                var index = (home + offset) & ShardMask;
                if ((contended & (1 << index)) == 0)
                    continue;
                var donor = Shards[index];
                lock (donor.Gate)
                {
                    if (donor.Count != 0)
                        return donor.PopUnderGate();
                }
            }

            return null;
        }

        private static void Return(RpcRequestOperation<T> operation)
        {
            var home = Environment.CurrentManagedThreadId & ShardMask;
            var local = Shards[home];
            if (Volatile.Read(ref local.FastSlot) is null &&
                Interlocked.CompareExchange(ref local.FastSlot, operation, null) is null)
                return;

            lock (local.Gate)
            {
                if (local.Count < ShardStackCapacity)
                {
                    local.PushUnderGate(operation);
                    return;
                }
            }

            for (var offset = 1; offset < ShardCount; offset++)
            {
                var spare = Shards[(home + offset) & ShardMask];
                if (Volatile.Read(ref spare.FastSlot) is null &&
                    Interlocked.CompareExchange(ref spare.FastSlot, operation, null) is null)
                    return;
                if (Volatile.Read(ref spare.Count) >= ShardStackCapacity || !spare.Gate.TryEnter())
                    continue;

                try
                {
                    if (spare.Count < ShardStackCapacity)
                    {
                        spare.PushUnderGate(operation);
                        return;
                    }
                }
                finally
                {
                    spare.Gate.Exit();
                }
            }
        }

        private static RetainedShard[] CreateShards()
        {
            var shards = new RetainedShard[ShardCount];
            for (var i = 0; i < ShardCount; i++)
                shards[i] = new RetainedShard();
            return shards;
        }

        private sealed class RetainedShard
        {
            internal readonly PoolCacheLinePad PadBefore = default;
            internal RpcRequestOperation<T>? FastSlot;
            internal readonly Lock Gate = new();
            internal int Count;
            private RpcRequestOperation<T>?[]? _items;
            internal readonly PoolCacheLinePad PadAfter = default;

            internal RpcRequestOperation<T> PopUnderGate()
            {
                var items = _items!;
                var index = --Count;
                var item = items[index]!;
                items[index] = null;
                return item;
            }

            internal void PushUnderGate(RpcRequestOperation<T> operation)
            {
                var items = _items;
                if (items is null)
                {
                    items = new RpcRequestOperation<T>?[16];
                    _items = items;
                }
                else if (Count == items.Length)
                {
                    var nextLength = Math.Min(ShardStackCapacity, items.Length * 2);
                    Array.Resize(ref items, nextLength);
                    _items = items;
                }

                items[Count++] = operation;
            }

            internal int CountMatchesUnderGate(RpcRequestOperation<T> target)
            {
                var items = _items;
                if (items is null)
                    return 0;

                var matches = 0;
                for (var i = 0; i < Count; i++)
                {
                    if (ReferenceEquals(items[i], target))
                        matches++;
                }
                return matches;
            }
        }
    }

    private sealed class PendingCall
    {
        private const int MaxRetained = 4096;
        private const int ShardCount = 8;
        private const int ShardMask = ShardCount - 1;
        private const int ShardStackCapacity = (MaxRetained / ShardCount) - 1;
        private static readonly RetainedShard[] Shards = CreateShards();

        internal static int TotalRetainedForTests()
        {
            var total = 0;
            foreach (var shard in Shards)
            {
                if (Volatile.Read(ref shard.FastSlot) is not null)
                    total++;
                lock (shard.Gate)
                    total += shard.Count;
            }
            return total;
        }

        private OutboundPendingTable? _table;
        private CancellationTokenRegistration _cancellationRegistration;
        private IPendingCallCompletionObserver? _completionObserver;
        private bool _registered;
        private bool _requestPublished;

        public Lock CompletionGate { get; } = new();

        private long _generation;
        private long _id;
        public long Id => _id;
        public int PageIndex { get; set; } = -1;
        public PendingCallKind Kind { get; private set; }
        public IRpcOperation? Operation { get; private set; }
        public IStreamDispatcher? Dispatcher { get; private set; }
        public long DispatcherGeneration { get; private set; }
        public RpcDeadline Deadline { get; private set; }
        public CancellationToken CancellationToken { get; private set; }
        public CancellationToken ProducerCancellationToken
            => InputProducer?.ProducerToken ?? CancellationToken.None;
        public PendingInputProducer? InputProducer { get; private set; }
        public IPendingCallCompletionObserver? CompletionObserver => _completionObserver;
        // Keep the ordinary pending entry the same size. A monitored attempt
        // carries its optional interceptor observation in the sample instead.
        internal object? Observation { get; set; }
        internal SharpLinkInvocationObservation? ResponseObservation => Observation is CanarySampler.Sample sample
            ? sample.Response : (SharpLinkInvocationObservation?)Observation;

        /// <summary>
        /// Whether the owning Request frame reached the session send queue while this call was
        /// still live.
        /// </summary>
        /// <remarks>
        /// Written once by the publisher while it holds <see cref="CompletionGate"/> and only read
        /// after the call left the slot, so the gate orders the flag against every terminal
        /// transition. A terminal transition that observes this as false must not emit a cancel:
        /// the peer would discard a cancel for a request it never received.
        /// </remarks>
        public bool RequestPublished => _requestPublished;

        // The pool is shared by connections with independent request IDs. A stale
        // slot reference can acquire a matching ID elsewhere, even between two
        // rentals into the same slot. Bracket the slot and ID with one generation.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool MatchesSlot(ref PendingCall? slot, long id)
        {
            var generation = Volatile.Read(ref _generation);
            return ReferenceEquals(Volatile.Read(ref slot), this) &&
                Volatile.Read(ref _id) == id &&
                Volatile.Read(ref _generation) == generation;
        }

        public void MarkRequestPublished()
        {
            _requestPublished = true;
            InputProducer?.MarkRequestPublished();
        }

        public static PendingCall Rent(
            OutboundPendingTable table,
            long id,
            PendingCallKind kind,
            IRpcOperation? operation,
            IStreamDispatcher? dispatcher,
            RpcDeadline deadline,
            CancellationToken cancellationToken,
            IPendingCallCompletionObserver? completionObserver)
        {
            var home = Environment.CurrentManagedThreadId & ShardMask;
            var call = TakeRetained(home) ?? new PendingCall();
            call._table = table;
            call._requestPublished = false;
            // A reader that sees a new ID must also see its generation.
            Volatile.Write(ref call._generation, unchecked(call._generation + 1));
            Volatile.Write(ref call._id, id);
            call.Kind = kind;
            call.Operation = operation;
            call.Dispatcher = dispatcher;
            // Only response streams own a dispatcher. Other calls never consult its generation.
            if (kind is PendingCallKind.ServerStreaming or PendingCallKind.DuplexStreaming)
                call.DispatcherGeneration = (dispatcher as IStreamLocalAbortDispatcher)?.CapturePhysicalLeaseGeneration() ?? 0;
            call.Deadline = deadline;
            call.CancellationToken = cancellationToken;
            call._completionObserver = completionObserver;
            call.InputProducer = kind switch
            {
                PendingCallKind.ClientStreaming or PendingCallKind.DuplexStreaming or
                    PendingCallKind.OneWayClientStreaming => new(),
                _ => null
            };
            call._cancellationRegistration = cancellationToken.CanBeCanceled
                ? cancellationToken.UnsafeRegister(static state =>
                {
                    var pending = (PendingCall)state!;
                    pending._table?.TryComplete(
                        pending.Id,
                        PendingCallCompletionReason.UserCancellation);
                }, call)
                : default;
            (completionObserver as IPendingCallObserverLifetime)?.RetainPendingCall();
            return call;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool DisposeCancellationRegistration(ref List<Exception>? failures)
            => _cancellationRegistration == default || DisposeLiveRegistration(ref failures);

        private bool DisposeLiveRegistration(ref List<Exception>? failures)
        {
            try
            {
                _cancellationRegistration.Dispose();
                return true;
            }
            catch (Exception failure)
            {
                // Dispose can be interrupted while the callback still owns this object.
                // It must never see a different rental's table or request ID.
                (failures ??= []).Add(failure);
                return false;
            }
        }

        public bool IsRegistered => Volatile.Read(ref _registered);

        public void MarkRegistered() => Volatile.Write(ref _registered, true);

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void WaitForRegistration(ref List<Exception>? failures)
        {
            var spinner = new SpinWait();
            ThreadInterruptedException? interrupted = null;
            while (!IsRegistered)
            {
                try { spinner.SpinOnce(); }
                catch (ThreadInterruptedException error) { interrupted ??= error; }
            }
            if (interrupted is not null)
                (failures ??= []).Add(interrupted);
        }

        public Task? CancelProducer(PendingCallCompletionReason reason, IPendingCallOwner owner, bool failedInput)
        {
            var admission = InputProducer;
            InputProducer = null;
            if (failedInput && admission is { Peer: false })
                return admission.CancelFailedInputAsync(owner);
            admission?.Terminate(reason, owner);
            return null;
        }

        public void ReturnUnused()
        {
            List<Exception>? failures = null;
            var reusable = DisposeCancellationRegistration(ref failures);
            try { InputProducer?.Release(); }
            catch (Exception failure) { (failures ??= []).Add(failure); }
            try { ReturnCompleted(reusable); }
            catch (Exception failure) { (failures ??= []).Add(failure); }
            ThrowTerminalCleanupFailures(failures);
        }

        public void ReturnCompleted(bool reusable)
        {
            var observer = _completionObserver as IPendingCallObserverLifetime;
            _table = null;
            Volatile.Write(ref _id, 0);
            PageIndex = -1;
            Kind = default;
            Operation = null;
            Dispatcher = null;
            Deadline = default;
            CancellationToken = CancellationToken.None;
            _completionObserver = null;
            Observation = null;
            InputProducer = null;
            _cancellationRegistration = default;
            Volatile.Write(ref _registered, false);
            observer?.ReleasePendingCall();
            if (!reusable)
                return;

            var home = Environment.CurrentManagedThreadId & ShardMask;
            var local = Shards[home];
            if (Volatile.Read(ref local.FastSlot) is null &&
                Interlocked.CompareExchange(ref local.FastSlot, this, null) is null)
                return;

            lock (local.Gate)
            {
                if (local.Count < ShardStackCapacity)
                {
                    local.PushUnderGate(this);
                    return;
                }
            }

            for (var offset = 1; offset < ShardCount; offset++)
            {
                var spare = Shards[(home + offset) & ShardMask];
                if (Volatile.Read(ref spare.FastSlot) is null &&
                    Interlocked.CompareExchange(ref spare.FastSlot, this, null) is null)
                    return;
                if (Volatile.Read(ref spare.Count) >= ShardStackCapacity || !spare.Gate.TryEnter())
                    continue;

                try
                {
                    if (spare.Count < ShardStackCapacity)
                    {
                        spare.PushUnderGate(this);
                        return;
                    }
                }
                finally
                {
                    spare.Gate.Exit();
                }
            }
        }

        private static PendingCall? TakeRetained(int home)
        {
            var local = Shards[home];
            if (Volatile.Read(ref local.FastSlot) is not null)
            {
                var fast = Interlocked.Exchange(ref local.FastSlot, null);
                if (fast is not null)
                    return fast;
            }

            if (Volatile.Read(ref local.Count) != 0)
            {
                lock (local.Gate)
                {
                    if (local.Count != 0)
                        return local.PopUnderGate();
                }
            }

            var contended = 0;
            for (var offset = 1; offset < ShardCount; offset++)
            {
                var index = (home + offset) & ShardMask;
                var donor = Shards[index];
                if (Volatile.Read(ref donor.FastSlot) is not null)
                {
                    var fast = Interlocked.Exchange(ref donor.FastSlot, null);
                    if (fast is not null)
                        return fast;
                }

                if (Volatile.Read(ref donor.Count) == 0)
                    continue;
                if (!donor.Gate.TryEnter())
                {
                    contended |= 1 << index;
                    continue;
                }

                try
                {
                    if (donor.Count != 0)
                        return donor.PopUnderGate();
                }
                finally
                {
                    donor.Gate.Exit();
                }
            }

            if (contended == 0)
                return null;

            for (var offset = 1; offset < ShardCount; offset++)
            {
                var index = (home + offset) & ShardMask;
                if ((contended & (1 << index)) == 0)
                    continue;
                var donor = Shards[index];
                lock (donor.Gate)
                {
                    if (donor.Count != 0)
                        return donor.PopUnderGate();
                }
            }

            return null;
        }

        private static RetainedShard[] CreateShards()
        {
            var shards = new RetainedShard[ShardCount];
            for (var i = 0; i < ShardCount; i++)
                shards[i] = new RetainedShard();
            return shards;
        }

        private sealed class RetainedShard
        {
            internal readonly PoolCacheLinePad PadBefore = default;
            internal PendingCall? FastSlot;
            internal readonly Lock Gate = new();
            internal int Count;
            private PendingCall?[]? _items;
            internal readonly PoolCacheLinePad PadAfter = default;

            internal PendingCall PopUnderGate()
            {
                var items = _items!;
                var index = --Count;
                var call = items[index]!;
                items[index] = null;
                return call;
            }

            internal void PushUnderGate(PendingCall call)
            {
                var items = _items;
                if (items is null)
                {
                    items = new PendingCall?[16];
                    _items = items;
                }
                else if (Count == items.Length)
                {
                    var nextLength = Math.Min(ShardStackCapacity, items.Length * 2);
                    Array.Resize(ref items, nextLength);
                    _items = items;
                }

                items[Count++] = call;
            }
        }
    }
}
