using System.Reflection;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    // Keep the generated contracts and stubs. Give this node a two-member group
    // with the same disposable singleton used for the single-service cases.
    private sealed class RolloutManifest : ISharpLinkGeneratedAssemblyManifest
    {
        private readonly ISharpLinkGeneratedAssemblyManifest _source = InitializedManifest(typeof(INodeV5Counter).Assembly);
        private readonly SharpLinkGeneratedContractDescriptor[] _contracts;
        private readonly SharpLinkGeneratedServiceDescriptor[] _services;
        internal Action? Comparing;
        internal int Reads;
        internal int Activations;
        internal long CounterId => _contracts[0].ContractId;

        internal RolloutManifest()
        {
            var counter = _source.Contracts.Single(c => c.ContractType == typeof(INodeV5Counter));
            _contracts = [counter, _source.Contracts.Single(c => c.ContractType == typeof(IJsonFlow))];
            _services =
            [
                new(typeof(INodeV5Counter), typeof(Counter), counter.ContractName, typeof(Counter).FullName!,
                    counter.ContractId, counter.Fingerprint, SharpLinkServiceLifetime.Singleton, [], CreateCounter),
                _source.Services.Single(s => s.ContractType == typeof(IJsonFlow))
            ];
        }

        internal Counter CreateCounter(IServiceProvider services) => new(++Activations);

        public int ApiVersion => _source.ApiVersion;
        public int ProtocolVersion => _source.ProtocolVersion;
        public string GeneratorVersion => _source.GeneratorVersion;
        public Assembly OwnerAssembly => _source.OwnerAssembly;
        public string CompileTimeDescriptor => _source.CompileTimeDescriptor;
        public IReadOnlyList<IRpcGeneratedCodecFactory> Codecs => _source.Codecs;
        public IReadOnlyList<IRpcGeneratedCodecFactory> ContractCodecs => _source.ContractCodecs;
        public IReadOnlyList<string> Dependencies => [];
        public IReadOnlyList<SharpLinkGeneratedContractDescriptor> Contracts
        {
            get { ++Reads; return _contracts; }
        }
        public IReadOnlyList<SharpLinkGeneratedServiceDescriptor> Services
        {
            get { ++Reads; return _services; }
        }

        public RpcHash128 RpcAssemblyHash
        {
            get
            {
                // Preserves reads the assembly identity after taking the primary
                // snapshot. Disarm first so a competing stage can compare too.
                Interlocked.Exchange(ref Comparing, null)?.Invoke();
                return _source.RpcAssemblyHash;
            }
        }
    }

    // Exercise native admission and activation with an exact generation, without
    // involving transport shutdown. Match the lease accounting in PeerCall.
    private static async Task<RpcServiceCall<INodeV5Counter>> HoldRolloutCall(
        SharpLinkNode node, ServiceGeneration generation, CancellationToken token)
    {
        var contract = generation.Contract;
        var method = contract.Methods.Single(m => m.Name == nameof(INodeV5Counter.Add));
        var lease = await node.AcquireAsync<INodeV5Counter>(null, "api", null, "held",
            contract.ContractId, method.MethodId, generation.Generation, token);
        NodeTelemetry.Lease(1);
        try
        {
            await lease.ActivateAsync("held");
            return lease;
        }
        catch
        {
            await lease.DisposeAsync();
            throw;
        }
    }

    private static void CheckRolloutReceipt(RpcRegistration owner, ChangeReceipt receipt,
        long revision, IReadOnlyCollection<long> contracts, bool immediate)
    {
        Check(receipt.OperationId != Guid.Empty && receipt.RevisionStamp ==
            new RpcChangeRevision(owner.Node.PublisherEpoch, owner.RegistrationId, revision) &&
            receipt.AffectedContracts.Order().SequenceEqual(contracts.Order()) &&
            ReferenceEquals(receipt, owner.Node.GetChange(receipt.OperationId)) &&
            ReferenceEquals(receipt, owner.Node.TryGetChange(receipt.OperationId).Value),
            "The original receipt, its owner, revision or contract set changed.");
        if (immediate)
            Check(receipt.Retirement is { ReferencesReleased: true, RemainingCalls: 0, RemainingStreams: 0 } &&
                receipt.Retirement.WhenReleased.IsCompletedSuccessfully, "An empty retirement retained work.");
    }

    private static async Task CheckRolloutObservers(Retirement retirement, Counter held)
    {
        using var wait = new CancellationTokenSource();
        using var drain = new CancellationTokenSource();
        var waiting = retirement.WaitAsync(wait.Token);
        var draining = retirement.DrainAsync(TimeSpan.FromMinutes(1), drain.Token);
        Check(!waiting.IsCompleted && !draining.IsCompleted, "The old call was missing from retirement.");
        wait.Cancel();
        await ExpectAsync<OperationCanceledException>(() => waiting, e => e.CancellationToken == wait.Token);
        Check(!draining.IsCompleted, "Canceling WaitAsync ended another observation.");
        drain.Cancel();
        await ExpectAsync<OperationCanceledException>(() => draining, e => e.CancellationToken == drain.Token);
        Check(retirement is { RemainingCalls: 1, RemainingStreams: 0, ReferencesReleased: false } &&
            !retirement.WhenReleased.IsCompleted && held.Released == 0, "An observer released the old call.");
    }
}
