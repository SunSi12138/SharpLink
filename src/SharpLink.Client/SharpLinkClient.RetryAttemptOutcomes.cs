using System.Numerics;

namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    private const int MaxRetainedRetryAttemptOutcomes = 32;
    private AttemptOutcomePool? _retryAttemptOutcomes;

    private AttemptOutcomeState RentRetryAttemptOutcome(RpcMethodDescriptor method)
    {
        var pool = Volatile.Read(ref _retryAttemptOutcomes);
        if (pool is null)
        {
            var created = new AttemptOutcomePool();
            pool = Interlocked.CompareExchange(ref _retryAttemptOutcomes, created, null) ?? created;
        }

        return pool.Rent(this, method);
    }

    private sealed class AttemptOutcomePool
    {
        private readonly RetryAttemptOutcomeState?[] _slots = new RetryAttemptOutcomeState?[MaxRetainedRetryAttemptOutcomes];
        private int _free = -1; // One bit per retained slot; no separate slot scan.

        internal AttemptOutcomeState Rent(SharpLinkClient client, RpcMethodDescriptor method)
        {
            var available = Volatile.Read(ref _free);
            if (available == 0)
                return new AttemptOutcomeState(client, method);

            var index = BitOperations.TrailingZeroCount(unchecked((uint)available));
            var flag = 1 << index;
            var observed = Interlocked.CompareExchange(ref _free, available & ~flag, available);
            if (observed != available)
            {
                if (observed == 0)
                    return new AttemptOutcomeState(client, method);

                // Use the open mask returned by the failed CAS once. A second failure falls back.
                index = BitOperations.TrailingZeroCount(unchecked((uint)observed));
                flag = 1 << index;
                if (Interlocked.CompareExchange(ref _free, observed & ~flag, observed) != observed)
                    return new AttemptOutcomeState(client, method);
            }

            try
            {
                var state = _slots[index] ??= new RetryAttemptOutcomeState(client, this, index);
                state.Begin(method);
                return state;
            }
            catch
            {
                Return(index, reusable: false);
                throw;
            }
        }

        internal void Return(int index, bool reusable)
        {
            if (!reusable)
                _slots[index] = null;
            // Publish the slot only after its prior owner has cleared or retired it.
            Interlocked.Or(ref _free, 1 << index);
        }
    }

    private sealed class RetryAttemptOutcomeState(
        SharpLinkClient client,
        AttemptOutcomePool pool,
        int index) : AttemptOutcomeState(client), IPendingCallObserverLifetime
    {
        private int _references;
        private bool _firstPendingReferenceReserved;

        public void Begin(RpcMethodDescriptor method)
        {
            // The logical call owns one reference and reserves one for its first pending entry.
            // Registration transfers the reservation before publishing the entry.
            _references = 2;
            _firstPendingReferenceReserved = true;
            Initialize(method);
        }

        void IPendingCallObserverLifetime.RetainPendingCall()
        {
            if (_firstPendingReferenceReserved)
            {
                _firstPendingReferenceReserved = false;
                return;
            }

            // A subsequent attempt can start before an earlier pending entry finishes returning.
            Interlocked.Increment(ref _references);
        }

        void IPendingCallObserverLifetime.ReleasePendingCall() => ReleaseReference();

        public void Release()
        {
            if (_firstPendingReferenceReserved)
            {
                // No pending entry acquired the reserved reference, so the call owns both.
                Return();
                return;
            }

            ReleaseReference();
        }

        private void ReleaseReference()
        {
            if (Interlocked.Decrement(ref _references) == 0)
                Return();
        }

        private void Return()
        {
            pool.Return(index, TryClearForReuse());
        }
    }
}
