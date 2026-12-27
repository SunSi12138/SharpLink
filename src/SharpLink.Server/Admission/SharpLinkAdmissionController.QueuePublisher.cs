using System.Threading.RateLimiting;
using System.Threading.Tasks.Sources;

namespace SharpLink.Server;

internal sealed partial class SharpLinkAdmissionController
{
    private const int PublisherSlots = 16;
    private RateWaitPublisher?[]? _ratePublishers;
    private ConcurrencyWaitPublisher?[]? _concurrencyPublishers;

    private static T RentPublisher<T>(ref T?[]? publishers) where T : WaitPublisher<T>, new()
    {
        var cache = Volatile.Read(ref publishers);
        if (cache is null)
        {
            var slots = new T?[PublisherSlots];
            cache = Interlocked.CompareExchange(ref publishers, slots, null) ?? slots;
        }

        int first = Environment.CurrentManagedThreadId;
        for (var i = 0; i < cache.Length; i++)
        {
            ref var slot = ref cache[(first + i) & (PublisherSlots - 1)];
            if (Volatile.Read(ref slot) is not null &&
                Interlocked.Exchange(ref slot, null) is { } publisher)
                return publisher;
        }
        return new T { Cache = cache };
    }

    private sealed class RateWaitPublisher : WaitPublisher<RateWaitPublisher>
    {
        private ValueTask<RateLimitLease> _pending;
        private Action? _resume;

        internal ValueTask<AdmissionDecision> Start(
            AdmissionQueueWait wait, ValueTask<RateLimitLease> pending, ServerCallCancellationLease logicalOwner)
        {
            var task = Begin(in wait, logicalOwner);
            _pending = pending;
            if (pending.IsCompleted)
                Resume();
            else
                pending.ConfigureAwait(false).GetAwaiter().OnCompleted(_resume ??= Resume);
            return task;
        }

        private void Resume()
        {
            var pending = _pending;
            _pending = default;
            PublishDecision(pending);
        }
    }

    private sealed class ConcurrencyWaitPublisher : WaitPublisher<ConcurrencyWaitPublisher>,
        ResizableConcurrencyState.IReservedWaiter, IDeferredAdmissionCancellation, IThreadPoolWorkItem
    {
        private static readonly ContextCallback ResumeContext = static state => ((ConcurrencyWaitPublisher)state!).Resume();
        private ResizableConcurrencyState.WaiterState _state;
        private RateLimitLease? _lease;
        private Exception? _registrationFailure;
        private ExecutionContext? _context;
        private int _ready;
        private bool _attached;
        private int _detachedFinished;
        private ServerCallCancellationState.DeferredWaitSlot? _slot;

        internal static ConcurrencyWaitPublisher RentFor(ServerCallCancellationState caller)
        {
            var slot = caller.GetDeferredWaitSlot();
            return (ConcurrencyWaitPublisher?)Interlocked.Exchange(ref slot.Spare, null) ??
                new ConcurrencyWaitPublisher { _slot = slot };
        }

        public RpcDeadline NativeDeadline => Wait.NativeDeadline;
        public ref ResizableConcurrencyState.WaiterState State => ref _state;

        internal ValueTask<AdmissionDecision> Start(
            in AdmissionQueueWait wait, ResizableConcurrencyState limiter, ServerCallCancellationLease logicalOwner)
        {
            var task = Begin(in wait, logicalOwner);
            var immediate = limiter.TryAcquireOrQueueReserved(
                this, wait.WaitToken, out _registrationFailure, out var drained);
            if (immediate is not null || drained)
            {
                _lease = immediate;
                return CompleteInlineAsync(task);
            }

            if (wait.NativeDeferredCaller is { } caller)
            {
                if (caller.TryAttachDeferredAdmissionCancellation(this))
                    _attached = true;
                else
                    limiter.CancelWaiter(this);
            }

            // A synchronous cancellation or grant may beat token registration.
            // Only let it publish after the installer has fenced any late callback.
            // If the grant comes second it must resume off the releasing thread.
            _context = ExecutionContext.Capture();
            return Interlocked.Exchange(ref _ready, 1) == 0 ? task : CompleteInlineAsync(task);
        }

        private async ValueTask<AdmissionDecision> CompleteInlineAsync(ValueTask<AdmissionDecision> task)
        {
            // Match ConsumeReadyAsValueTask's async entry boundary. Synchronous
            // queue metrics may change AsyncLocal values or the synchronization context.
            // Resume settles the receipt before the await, so this never suspends.
            Resume();
            return await task.ConfigureAwait(false);
        }

        public void Publish(RateLimitLease result, bool mayRetain)
        {
            _lease = result;
            Signal();
        }

        public void PublishCanceled(CancellationToken token) => Signal();

        public void CancelFromDeferredCaller()
        {
            // The caller claimed the link under its terminal gate but invokes us
            // outside it. A grant or timeout can already be in publication.
            try { _state.Owner.CancelWaiter(this); }
            finally
            {
                ReleaseDetachedState();
                FinishDeferredCancellation();
            }
        }

        // Only a claimed callback can overlap Resume. The second of the two
        // releases the limiter and token even if the decision stays unread.
        private void ReleaseDetachedState()
        {
            if (Interlocked.Exchange(ref _detachedFinished, 1) == 0)
                return;
            _state = default;
            _detachedFinished = 0;
        }

        protected override void Recycle(bool reusable)
        {
            if (!reusable)
                return;
            if (_slot is { } slot)
            {
                // A late third party can finish after another lease of the call
                // has already used the empty slot. Never displace its result.
                Interlocked.CompareExchange(ref slot.Spare, this, null);
                return;
            }
            base.Recycle(reusable);
        }

        private void Signal()
        {
            if (Interlocked.Exchange(ref _ready, 1) != 0)
                ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: true);
        }

        void IThreadPoolWorkItem.Execute()
        {
            if (_context is { } context)
                ExecutionContext.Run(context, ResumeContext, this);
            else
                Resume();
        }

        private void Resume()
        {
            var lease = _lease;
            var failure = _registrationFailure;
            if (failure is not null && ReferenceEquals(lease, ResizableConcurrencyState.ReservedPermitSentinel))
            {
                try { _state.Owner.ReleaseReservedPermit(); }
                catch (Exception) { } // Preserve the registration fault.
            }

            var callbackClaimed = _attached && !Wait.NativeDeferredCaller!.TryDetachDeferredAdmissionCancellation(this);
            if (callbackClaimed)
                ReleaseDetachedState();
            else
                _state = default;
            _attached = false;
            _context = null;
            _lease = null;
            _registrationFailure = null;
            _ready = 0;
            PublishDecision(lease is null ? default : ValueTask.FromResult<RateLimitLease>(lease),
                failure, canceledWait: lease is null && failure is null, callbackClaimed: callbackClaimed);
        }
    }

    private abstract class WaitPublisher<T> : IValueTaskSource<AdmissionDecision> where T : WaitPublisher<T>
    {
        private const int ProducerDone = 1;
        private const int ConsumerDone = 2;
        private const int DeferredDone = 4;
        private const int AllDone = ProducerDone | ConsumerDone | DeferredDone;
        private ManualResetValueTaskSourceCore<AdmissionDecision> _result;
        protected AdmissionQueueWait Wait;
        private ServerCallCancellationLease _logicalOwner;
        private int _finished;
        internal T?[] Cache { get; init; } = null!;

        protected ValueTask<AdmissionDecision> Begin(in AdmissionQueueWait wait, ServerCallCancellationLease logicalOwner)
        {
            _finished = 0;
            Wait = wait;
            _logicalOwner = logicalOwner;
            return new ValueTask<AdmissionDecision>(this, _result.Version);
        }

        protected void PublishDecision(
            ValueTask<RateLimitLease> pending, Exception? failure = null, bool canceledWait = false,
            bool callbackClaimed = false)
        {
            var wait = Wait;
            var logicalOwner = _logicalOwner;
            Wait = default;
            _logicalOwner = default;
            try
            {
                AdmissionDecision decision;
                try
                {
                    // Dispose the timer, request and controller queue charge
                    // before publication, independently of response observation.
                    decision = ConsumeReadyWait(ref wait, pending, failure, logicalOwner, canceledWait);
                }
                catch (Exception exception)
                {
                    _result.SetException(exception);
                    return;
                }
                _result.SetResult(decision);
            }
            finally
            {
                Finish(callbackClaimed ? ProducerDone : ProducerDone | DeferredDone);
            }
        }

        AdmissionDecision IValueTaskSource<AdmissionDecision>.GetResult(short token)
        {
            if (_result.GetStatus(token) == ValueTaskSourceStatus.Pending)
                return _result.GetResult(token);

            try { return _result.GetResult(token); }
            finally { Finish(ConsumerDone); }
        }

        ValueTaskSourceStatus IValueTaskSource<AdmissionDecision>.GetStatus(short token) => _result.GetStatus(token);

        void IValueTaskSource<AdmissionDecision>.OnCompleted(
            Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => _result.OnCompleted(continuation, state, token, flags);

        protected void FinishDeferredCancellation() => Finish(DeferredDone);

        private void Finish(int party)
        {
            if (Interlocked.Or(ref _finished, party) != (AllDone ^ party))
                return;

            // A detached cancellation may read the old limiter even after
            // consumption. Only recycle after all parties have acknowledged it,
            // and never reissue a wrapped token.
            bool reusable = _result.Version != short.MaxValue;
            _result.Reset();
            Recycle(reusable);
        }

        protected virtual void Recycle(bool reusable)
        {
            if (!reusable)
                return;

            var cache = Cache;
            int first = Environment.CurrentManagedThreadId;
            for (var i = 0; i < cache.Length; i++)
            {
                ref var slot = ref cache[(first + i) & (PublisherSlots - 1)];
                if (Volatile.Read(ref slot) is null && Interlocked.CompareExchange(ref slot, (T)this, null) is null)
                    return;
            }
        }
    }
}
