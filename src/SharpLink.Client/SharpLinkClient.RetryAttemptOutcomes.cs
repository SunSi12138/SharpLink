namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    private const int MaxRetainedRetryAttemptOutcomes = 32;
    private RetryAttemptOutcomeState?[]? _retryAttemptOutcomes;

    private AttemptOutcomeState RentRetryAttemptOutcome(RpcMethodDescriptor method)
    {
        var pool = Volatile.Read(ref _retryAttemptOutcomes);
        if (pool is null)
        {
            var created = new RetryAttemptOutcomeState?[MaxRetainedRetryAttemptOutcomes];
            pool = Interlocked.CompareExchange(ref _retryAttemptOutcomes, created, null) ?? created;
        }

        for (var index = 0; index < pool.Length; index++)
        {
            var outcome = Volatile.Read(ref pool[index]);
            if (outcome is null)
            {
                var created = new RetryAttemptOutcomeState(this, pool, index);
                outcome = Interlocked.CompareExchange(ref pool[index], created, null) ?? created;
            }

            if (outcome.TryBegin(method))
                return outcome;
        }

        return new AttemptOutcomeState(this, method);
    }

    private const int SingleAttemptProbeLimit = 12;

    // A slot index is only a locality hint. It neither retains the client nor grants ownership.
    [ThreadStatic]
    private static int s_singleAttemptProbe;

    private AttemptOutcomeState RentSingleAttemptOutcome(RpcMethodDescriptor method)
    {
        var pool = Volatile.Read(ref _retryAttemptOutcomes);
        if (pool is null)
        {
            var created = new RetryAttemptOutcomeState?[MaxRetainedRetryAttemptOutcomes];
            pool = Interlocked.CompareExchange(ref _retryAttemptOutcomes, created, null) ?? created;
        }

        // Keep warm, under-capacity reuse. When there are more logical calls than slots,
        // do not walk all 32 busy entries before falling back to the original allocation.
        var probes = Volatile.Read(ref _activeLogicalInvocations) > MaxRetainedRetryAttemptOutcomes
            ? SingleAttemptProbeLimit
            : MaxRetainedRetryAttemptOutcomes;
        const int mask = MaxRetainedRetryAttemptOutcomes - 1; // The fixed capacity is a power of two.
        var first = s_singleAttemptProbe;
        for (var offset = 0; offset < probes; offset++)
        {
            var index = (first + offset) & mask;
            var outcome = Volatile.Read(ref pool[index]);
            if (outcome is null)
            {
                var created = new RetryAttemptOutcomeState(this, pool, index);
                outcome = Interlocked.CompareExchange(ref pool[index], created, null) ?? created;
            }

            if (outcome.TryBegin(method))
            {
                s_singleAttemptProbe = index;
                return outcome;
            }
        }

        // A later call can try a different span after this bounded miss.
        s_singleAttemptProbe = (first + probes) & mask;
        return new AttemptOutcomeState(this, method);
    }

    private sealed class RetryAttemptOutcomeState(
        SharpLinkClient client,
        RetryAttemptOutcomeState?[] pool,
        int index) : AttemptOutcomeState(client), IPendingCallObserverLifetime
    {
        private int _inUse;
        private int _references;
        private bool _firstPendingReferenceReserved;

        public bool TryBegin(RpcMethodDescriptor method)
        {
            if (Volatile.Read(ref _inUse) != 0 || Interlocked.CompareExchange(ref _inUse, 1, 0) != 0)
                return false;

            // The logical call owns one reference and reserves one for its first pending entry.
            // Registration transfers the reservation before publishing the entry.
            _references = 2;
            _firstPendingReferenceReserved = true;
            try
            {
                Initialize(method);
                return true;
            }
            catch
            {
                Volatile.Write(ref pool[index], null);
                throw;
            }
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
            if (TryClearForReuse())
                Volatile.Write(ref _inUse, 0);
            else
                Volatile.Write(ref pool[index], null);
        }
    }
}
