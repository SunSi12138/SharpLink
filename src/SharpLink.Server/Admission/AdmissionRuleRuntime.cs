using System.Runtime.CompilerServices;

namespace SharpLink.Server;

internal readonly record struct AdmissionLimiterSlot(
    IAdmissionLimiter Limiter,
    string Scope,
    string Reason,
    bool RetainOnFailure);

/// <summary>Immutable per-program rule binding over independently owned stable component state.</summary>
internal partial class AdmissionRuleRuntime : IDisposable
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

    internal AdmissionLimiterSlot SingleSlot => _slots[0];

    internal AdmissionRequest CreateSingleUnpartitionedRequest()
        => new(_slots, 1, partition: null);

    // The captured generation owns the descriptors; the request still owns its leases.
    internal AdmissionRequest CreatePartitionRequest(AdmissionPartitionRuntimeGeneration partition)
        => new(_slots, _slots.Length, partition);

    internal AdmissionRequest CreateMixedPartitionRequest(AdmissionPartitionRuntimeGeneration partition)
        => new(_slots, _slots.Length + partition.Runtime.SlotCount, partition);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ref readonly AdmissionLimiterSlot GetBorrowedSlot(int index) => ref _slots[index];

    internal ResizableConcurrencyState? ConcurrencyState { get; }

    internal AdmissionRateState? RateState { get; }

    internal AdmissionRateStateDefinition RateDefinition => RateState?.Definition ?? default;

    internal object? SharedStateForTests => (object?)ConcurrencyState ?? RateState;

    internal static AdmissionRuleRuntime CreateBound(
        ResizableConcurrencyState? concurrency,
        AdmissionRateState? rate,
        string scope,
        bool mayComposeStaticSlots = false)
        => mayComposeStaticSlots ? new CompositeProgramRule(concurrency, rate, scope) :
            new AdmissionRuleRuntime(concurrency, rate, scope, ownsStates: false);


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
