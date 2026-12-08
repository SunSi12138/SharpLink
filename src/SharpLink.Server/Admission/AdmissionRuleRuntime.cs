namespace SharpLink.Server;

internal sealed class AdmissionRuleRuntime : IDisposable
{
    private readonly AdmissionLimiterSlot[] _slots;
    private readonly bool _ownsStates;

    private AdmissionRuleRuntime(
        ResizableConcurrencyState? concurrency,
        AdmissionRateState? rate,
        string scope,
        bool ownsStates)
    {
        ConcurrencyState = concurrency;
        RateState = rate;
        _ownsStates = ownsStates;
        var slotCount = (concurrency is null ? 0 : 1) + (rate is null ? 0 : 1);
        _slots = new AdmissionLimiterSlot[slotCount];
        var index = 0;
        if (concurrency is not null)
            _slots[index++] = new AdmissionLimiterSlot(concurrency, scope, "concurrency", RetainOnFailure: false);
        if (rate is not null)
            _slots[index] = new AdmissionLimiterSlot(rate, scope, "rate", RetainOnFailure: true);
    }

    internal int SlotCount => _slots.Length;

    internal bool TryGetSingleConcurrencySlot(out AdmissionLimiterSlot slot)
    {
        if (_slots.Length == 1 && ConcurrencyState is not null)
        {
            slot = _slots[0];
            return true;
        }

        slot = default;
        return false;
    }

    // The captured generation owns the descriptors; the request still owns its leases.
    internal AdmissionRequest CreatePartitionRequest(AdmissionPartitionLease partition)
        => new(_slots, _slots.Length, partition);

    internal ResizableConcurrencyState? ConcurrencyState { get; }

    internal AdmissionRateState? RateState { get; }

    internal AdmissionRateStateDefinition RateDefinition => RateState?.Definition ?? default;

    internal object? SharedStateForTests => (object?)ConcurrencyState ?? RateState;

    internal static AdmissionRuleRuntime CreateBound(
        ResizableConcurrencyState? concurrency,
        AdmissionRateState? rate,
        string scope)
        => new(concurrency, rate, scope, ownsStates: false);



    internal void AppendTo(AdmissionLimiterSlot[] destination, ref int count)
    {
        foreach (var slot in _slots)
            destination[count++] = slot;
    }

    public void Dispose()
    {
        if (!_ownsStates)
            return;
        ConcurrencyState?.Dispose();
        RateState?.Dispose();
    }
}
