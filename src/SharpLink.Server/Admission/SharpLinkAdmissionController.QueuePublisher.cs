using System.Threading.RateLimiting;
using System.Threading.Tasks.Sources;

namespace SharpLink.Server;

internal sealed partial class SharpLinkAdmissionController
{
    private const int RatePublisherSlots = 16;
    private RateWaitPublisher?[]? _ratePublishers;

    private RateWaitPublisher RentRateWaitPublisher()
    {
        var cache = Volatile.Read(ref _ratePublishers);
        if (cache is null)
        {
            var slots = new RateWaitPublisher?[RatePublisherSlots];
            cache = Interlocked.CompareExchange(ref _ratePublishers, slots, null) ?? slots;
        }

        int first = Environment.CurrentManagedThreadId;
        for (var i = 0; i < cache.Length; i++)
        {
            ref var slot = ref cache[(first + i) & (RatePublisherSlots - 1)];
            if (Volatile.Read(ref slot) is not null &&
                Interlocked.Exchange(ref slot, null) is { } publisher)
                return publisher;
        }
        return new RateWaitPublisher(cache);
    }

    private sealed class RateWaitPublisher(RateWaitPublisher?[] cache) : IValueTaskSource<AdmissionDecision>
    {
        private const int ProducerDone = 1;
        private const int ConsumerDone = 2;
        private ManualResetValueTaskSourceCore<AdmissionDecision> _result;
        private AdmissionQueueWait _wait;
        private ValueTask<RateLimitLease> _pending;
        private ServerCallCancellationLease _logicalOwner;
        private Action? _resume;
        private int _finished;

        internal ValueTask<AdmissionDecision> Start(
            AdmissionQueueWait wait, ValueTask<RateLimitLease> pending, ServerCallCancellationLease logicalOwner)
        {
            _finished = 0;
            _wait = wait;
            _pending = pending;
            _logicalOwner = logicalOwner;
            var task = new ValueTask<AdmissionDecision>(this, _result.Version);
            if (pending.IsCompleted)
                Publish();
            else
                pending.ConfigureAwait(false).GetAwaiter().OnCompleted(_resume ??= Publish);
            return task;
        }

        private void Publish()
        {
            var wait = _wait;
            var pending = _pending;
            var logicalOwner = _logicalOwner;
            _wait = default;
            _pending = default;
            _logicalOwner = default;
            try
            {
                AdmissionDecision decision;
                try
                {
                    // Dispose the timer, request and controller queue charge
                    // before publication, independently of response observation.
                    decision = ConsumeReadyWait(wait, pending, logicalOwner: logicalOwner);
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

            int first = Environment.CurrentManagedThreadId;
            for (var i = 0; i < cache.Length; i++)
            {
                ref var slot = ref cache[(first + i) & (RatePublisherSlots - 1)];
                if (Volatile.Read(ref slot) is null && Interlocked.CompareExchange(ref slot, this, null) is null)
                    return;
            }
        }
    }
}
