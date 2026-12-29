namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    internal readonly record struct PreparedClientMethodFacts(RpcMethodDescriptor Descriptor,
        RpcMetricIdentity MetricIdentity, int LocalMethodSlot);

    internal sealed class ContractPreparationCell
    {
        private ContractPreparation? _state;
        private FrozenDictionary<long, PreparedClientMethodFacts>? _methods;
        internal AutomaticPreparation? Automatic;
        internal BalancedHandshakeRoutes? HandshakeRoutes;
        internal RpcHash128? SupersededFingerprint;

        internal ContractPreparation Get() => LazyInitializer.EnsureInitialized(ref _state);

        // Only a not-yet-published replacement cell receives these dormant receipts.
        internal void InheritResumeReceipts(ContractPreparationCell previous)
            => _state = Volatile.Read(ref previous._state)?.CreateDormantResumeLineage();

        internal FrozenDictionary<long, PreparedClientMethodFacts> GetMethods(SharpLinkGeneratedContractDescriptor contract)
            => Volatile.Read(ref _methods) ?? PublishMethods(contract);

        private FrozenDictionary<long, PreparedClientMethodFacts> PublishMethods(SharpLinkGeneratedContractDescriptor contract)
        {
            // The descriptor belongs to the generated contract and may be shared.
            // Sort a private copy only when the declaration is not already ordered.
            var declared = contract.Methods;
            for (var i = 1; i < declared.Count; i++)
            {
                if (declared[i - 1].MethodId <= declared[i].MethodId)
                    continue;
                var copy = declared.ToArray();
                copy.AsSpan().Sort(static (a, b) => a.MethodId.CompareTo(b.MethodId));
                declared = copy;
                break;
            }

            var methods = new Dictionary<long, PreparedClientMethodFacts>(declared.Count);
            for (var slot = 0; slot < declared.Count; slot++)
            {
                var method = declared[slot];
                if (!methods.TryAdd(method.MethodId, new(method.Invocation, new RpcMetricIdentity(method.Invocation), slot)))
                    throw new NotSupportedException("The private site requires matching generated method facts.");
            }

            var frozen = methods.ToFrozenDictionary();
            return Interlocked.CompareExchange(ref _methods, frozen, null) ?? frozen;
        }
    }
}
