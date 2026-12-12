using System.Threading;

namespace SharpLink.Server;

internal partial class AdmissionRuleRuntime
{
    internal AdmissionRequest CreateUnpartitionedMultiSlotRequest(
        int count,
        AdmissionRuleRuntime? global,
        AdmissionRuleRuntime? contract,
        AdmissionRuleRuntime? method)
    {
        if (_slots.Length == count)
            return new AdmissionRequest(_slots, count, partition: null);

        // Only the most-specific matching rule can own this fixed combination
        // for its immutable program. Partition rules never have this field.
        var owner = this as CompositeProgramRule;
        var slots = owner is null ? null : Volatile.Read(ref owner.StaticSlots);
        if (slots is null)
        {
            var created = new AdmissionLimiterSlot[count];
            var next = 0;
            global?.AppendTo(created, ref next);
            contract?.AppendTo(created, ref next);
            method?.AppendTo(created, ref next);
            slots = owner is null ? created :
                Interlocked.CompareExchange(ref owner.StaticSlots, created, null) ?? created;
        }
        return new AdmissionRequest(slots, count, partition: null);
    }

    private sealed class CompositeProgramRule(
        ResizableConcurrencyState? concurrency, AdmissionRateState? rate, string scope)
        : AdmissionRuleRuntime(concurrency, rate, scope, ownsStates: false)
    {
        internal AdmissionLimiterSlot[]? StaticSlots;
    }
}
