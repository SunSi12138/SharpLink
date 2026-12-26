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
            var task = Begin(wait, logicalOwner);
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
        ResizableConcurrencyState.IWaiter, IThreadPoolWorkItem
    {
        private static readonly ContextCallback ResumeContext = static state => ((ConcurrencyWaitPublisher)state!).Resume();
        private ResizableConcurrencyState.WaiterState _state;
        private RateLimitLease? _lease;
        private Exception? _registrationFailure;
        private ExecutionContext? _context;
        private int _ready;

        public ref ResizableConcurrencyState.WaiterState State => ref _state;

        internal ValueTask<AdmissionDecision> Start(
            AdmissionQueueWait wait, ResizableConcurrencyState limiter, ServerCallCancellationLease logicalOwner)
        {
            var task = Begin(wait, logicalOwner);
            var immediate = limiter.TryAcquireOrQueueReserved(this, wait.WaitToken, out _registrationFailure);
            if (immediate is not null)
            {
                _lease = immediate;
                return CompleteInlineAsync(task);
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

            _context = null;
            _state = default;
            _lease = null;
            _registrationFailure = null;
            _ready = 0;
            PublishDecision(lease is null ? default : ValueTask.FromResult<RateLimitLease>(lease),
                failure, canceledWait: lease is null && failure is null);
        }
    }

    private abstract class WaitPublisher<T> : IValueTaskSource<AdmissionDecision> where T : WaitPublisher<T>
    {
        private const int ProducerDone = 1;
        private const int ConsumerDone = 2;
        private ManualResetValueTaskSourceCore<AdmissionDecision> _result;
        private AdmissionQueueWait _wait;
        private ServerCallCancellationLease _logicalOwner;
        private int _finished;
        internal T?[] Cache { get; init; } = null!;

        protected ValueTask<AdmissionDecision> Begin(AdmissionQueueWait wait, ServerCallCancellationLease logicalOwner)
        {
            _finished = 0;
            _wait = wait;
            _logicalOwner = logicalOwner;
            return new ValueTask<AdmissionDecision>(this, _result.Version);
        }

        protected void PublishDecision(
            ValueTask<RateLimitLease> pending, Exception? failure = null, bool canceledWait = false)
        {
            var wait = _wait;
            var logicalOwner = _logicalOwner;
            _wait = default;
            _logicalOwner = default;
            try
            {
                AdmissionDecision decision;
                try
                {
                    // Dispose the timer, request and controller queue charge
                    // before publication, independently of response observation.
                    decision = ConsumeReadyWait(wait, pending, failure, logicalOwner, canceledWait);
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
                Finish(ProducerDone);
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

        private void Finish(int party)
        {
            if (Interlocked.Or(ref _finished, party) != ((ProducerDone | ConsumerDone) ^ party))
                return;

            // The producer no longer touches the source and its one consumer is
            // finished. Clear the decision/context and never reissue a wrapped token.
            bool reusable = _result.Version != short.MaxValue;
            _result.Reset();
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
