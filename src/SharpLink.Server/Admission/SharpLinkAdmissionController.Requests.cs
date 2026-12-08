namespace SharpLink.Server;

internal sealed partial class SharpLinkAdmissionController
{
    private AdmissionRequest? CreateRequestOrResolveSingleSlot(
        SharpLinkAdmissionContext context,
        AdmissionPartitionLease? partitionLease,
        out AdmissionLimiterSlot singleSlot)
    {
        var global = _global;
        _contracts.TryGetValue(context.ContractId, out var contract);
        _methods.TryGetValue((context.ContractId, context.MethodId), out var method);
        var count = (global?.SlotCount ?? 0) +
                    (contract?.SlotCount ?? 0) +
                    (method?.SlotCount ?? 0) +
                    (partitionLease?.Runtime.SlotCount ?? 0);

        if (count == 1 && partitionLease is null)
        {
            var rule = global is { SlotCount: 1 } ? global
                : contract is { SlotCount: 1 } ? contract
                : method!;
            singleSlot = rule.SingleSlot;
            return null;
        }

        singleSlot = default;
        var slots = count == 0 ? Array.Empty<AdmissionLimiterSlot>() : new AdmissionLimiterSlot[count];
        count = 0;
        global?.AppendTo(slots, ref count);
        contract?.AppendTo(slots, ref count);
        method?.AppendTo(slots, ref count);
        partitionLease?.Runtime.AppendTo(slots, ref count);
        return new AdmissionRequest(slots, count, partitionLease);
    }
}
