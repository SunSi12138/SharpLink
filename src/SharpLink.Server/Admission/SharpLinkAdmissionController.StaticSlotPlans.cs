namespace SharpLink.Server;

internal sealed partial class SharpLinkAdmissionController
{
    private StaticSlotPlans? _staticSlotPlans;

    private AdmissionRequest CreateRequest(
        SharpLinkAdmissionContext context,
        AdmissionPartitionLease? partitionLease)
    {
        if (_staticSlotPlans is { } plans)
        {
            var selected = plans.Resolve(context.ContractId, context.MethodId);
            return new AdmissionRequest(selected, selected.Length, partition: null);
        }

        _contracts.TryGetValue(context.ContractId, out var contract);
        _methods.TryGetValue((context.ContractId, context.MethodId), out var method);
        var slots = ComposeSlots(_global, contract, method, partitionLease?.Runtime);
        return new AdmissionRequest(slots, slots.Length, partitionLease);
    }

    // A non-partitioned request uses only rule bindings from its captured
    // program. Share the immutable slots, never the per-request permit storage.
    private SharpLinkAdmissionController PrepareStaticSlotPlans()
    {
        if (_partitions is not null)
            return this;

        var contracts = _contracts.ToFrozenDictionary(
            static pair => pair.Key, pair => ComposeSlots(_global, pair.Value, null, null));
        var methods = _methods.ToFrozenDictionary(static pair => pair.Key, pair =>
        {
            _contracts.TryGetValue(pair.Key.ContractId, out var contract);
            return ComposeSlots(_global, contract, pair.Value, null);
        });
        _staticSlotPlans = new(ComposeSlots(_global, null, null, null), contracts, methods);
        return this;
    }

    private static AdmissionLimiterSlot[] ComposeSlots(
        AdmissionRuleRuntime? global,
        AdmissionRuleRuntime? contract,
        AdmissionRuleRuntime? method,
        AdmissionRuleRuntime? partition)
    {
        var count = (global?.SlotCount ?? 0) +
                    (contract?.SlotCount ?? 0) +
                    (method?.SlotCount ?? 0) +
                    (partition?.SlotCount ?? 0);
        var slots = count == 0 ? Array.Empty<AdmissionLimiterSlot>() : new AdmissionLimiterSlot[count];
        count = 0;
        global?.AppendTo(slots, ref count);
        contract?.AppendTo(slots, ref count);
        method?.AppendTo(slots, ref count);
        partition?.AppendTo(slots, ref count);
        return slots;
    }

    private sealed class StaticSlotPlans(
        AdmissionLimiterSlot[] global,
        FrozenDictionary<long, AdmissionLimiterSlot[]> contracts,
        FrozenDictionary<(long ContractId, long MethodId), AdmissionLimiterSlot[]> methods)
    {
        internal AdmissionLimiterSlot[] Resolve(long contractId, long methodId)
            => methods.TryGetValue((contractId, methodId), out var method) ? method :
               contracts.TryGetValue(contractId, out var contract) ? contract : global;
    }
}
