using CounterService = SharpLink.RpcService<SharpLink.IntegrationTests.INodeV5Counter>;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    // Each node sees one real generated counter descriptor. The stub callback
    // runs during generation preparation, long before any service activation.
    private sealed class SingleChangeManifest : ISharpLinkGeneratedAssemblyManifest
    {
        private readonly SharpLinkGeneratedContractDescriptor[] _contracts;
        private Action? _onStub;
        internal int Reads;
        internal long Contract => _contracts[0].ContractId;
        internal readonly long Add, Count;

        internal SingleChangeManifest()
        {
            var counter = InitializedManifest(OwnerAssembly).Contracts.Single(c => c.ContractType == typeof(INodeV5Counter));
            Add = counter.Methods.Single(m => m.Name == nameof(INodeV5Counter.Add)).MethodId;
            Count = counter.Methods.Single(m => m.Name == nameof(INodeV5Counter.Count)).MethodId;
            _contracts = [counter with
            {
                StubFactory = provider =>
                {
                    var stub = counter.StubFactory(provider);
                    Interlocked.Exchange(ref _onStub, null)?.Invoke();
                    return stub;
                }
            }];
        }

        public int ApiVersion => SharpLinkGeneratedManifestVersions.Api;
        public int ProtocolVersion => SharpLinkGeneratedManifestVersions.Protocol;
        public string GeneratorVersion => "single-change";
        public System.Reflection.Assembly OwnerAssembly => typeof(INodeV5Counter).Assembly;
        public RpcHash128 RpcAssemblyHash => new(1, 512);
        public string CompileTimeDescriptor => "single-change";
        public IReadOnlyList<SharpLinkGeneratedContractDescriptor> Contracts
        {
            get { Interlocked.Increment(ref Reads); return _contracts; }
        }
        public IReadOnlyList<SharpLinkGeneratedServiceDescriptor> Services => [];
        public IReadOnlyList<IRpcGeneratedCodecFactory> Codecs => [];
        public IReadOnlyList<string> Dependencies => [];

        internal SharpLinkNode Build() => SharpLinkNode.CreateBuilder().Gateway("api")
            .AllowAnonymous("api").UseGeneratedManifests([this]).Build();

        internal async Task AtStubAsync(SharpLinkNode node, Func<Task> writer, Action interrupt, CancellationToken ct)
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var resume = new ManualResetEventSlim();
            _onStub = () =>
            {
                Check(!NodeChangeGate(node).IsHeldByCurrentThread, "Stub factory ran under the node gate.");
                ChangeJournal.Current?.Step("stub.entered");
                entered.SetResult();
                resume.Wait(ct);
                ChangeJournal.Current?.Step("stub.resumed");
            };
            var pending = Task.Factory.StartNew(writer, CancellationToken.None, TaskCreationOptions.LongRunning,
                TaskScheduler.Default).Unwrap();
            try
            {
                await Task.WhenAny(entered.Task, pending).WaitAsync(ct);
                Check(entered.Task.IsCompletedSuccessfully && !pending.IsCompleted, "Missed the stub preparation barrier.");
                interrupt();
                Check(!pending.IsCompleted, "Writer returned while its stub was still paused.");
            }
            finally
            {
                resume.Set();
                await pending.WaitAsync(ct);
            }
        }

        internal async Task CheckRouteAsync(CounterService service, Counter expected, CancellationToken ct)
        {
            Check(ReferenceEquals(Current(service.Node), service), "The directory lost its published owner.");
            await using var call = await service.AcquireGatewayAsync("api", Add, new("probe", null), ct);
            Check(ReferenceEquals(call.Instance, expected), "The gateway selected the wrong generation.");
        }

        internal CounterService? Current(SharpLinkNode node)
            => (CounterService?)Directory(node).GetValueOrDefault(Contract);

        internal void CheckReceipt(CounterService service, ChangeReceipt receipt, long revision)
        {
            var node = service.Node;
            Check(receipt.OperationId != Guid.Empty && receipt.RevisionStamp ==
                new RpcChangeRevision(node.PublisherEpoch, service.RegistrationId, revision) &&
                receipt.AffectedContracts.Single() == Contract &&
                ReferenceEquals(node.TryGetChange(receipt.OperationId).Value, receipt) &&
                ReferenceEquals(node.GetChange(receipt.OperationId), receipt), "Lost or changed service receipt.");
        }

        internal void CheckLatest(CounterService service, ChangeReceipt receipt, long revision, bool removed)
        {
            CheckReceipt(service, receipt, revision);
            Check(ReferenceEquals(service.LastChange, receipt) && service.RevisionStamp == receipt.RevisionStamp &&
                History(service.Node).Count == revision && ReferenceEquals(Current(service.Node), removed ? null : service) &&
                (removed ? ReferenceEquals(service.Removed, receipt) && service.Primary.Count == 0 && service.Staged == null
                         : service.Removed == null && service.Primary.ContainsKey(Contract)),
                "The registration, directory and publication history disagree.");
        }

        // No other writers are running during these observations. Each node
        // has just one owner, so the history length must match its revision.
        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_directory")]
        private static extern ref Dictionary<long, RpcRegistration> Directory(SharpLinkNode node);
        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_history")]
        internal static extern ref Queue<ChangeReceipt> History(SharpLinkNode node);
    }

    private sealed class SingleOffer(SharpLinkNode node, bool factory, int value)
    {
        internal readonly Counter Instance = new(value);
        private int _activations;
        internal int Activations => _activations;

        private INodeV5Counter Activate(IServiceProvider services)
        {
            Check(!NodeChangeGate(node).IsHeldByCurrentThread, "Service factory ran under the node gate.");
            Interlocked.Increment(ref _activations);
            return Instance;
        }

        internal void CheckOwnership(bool used)
        {
            var expected = factory && used ? 1 : 0;
            Check(_activations == expected && Instance.Released == expected, "Wrong service activation or ownership.");
        }

        internal ChangeWrite<CounterService> Create(bool useTry, CancellationToken ct)
            => factory
                ? new(useTry, () => node.CreateServiceAsync<INodeV5Counter>(Activate, RpcLifetime.Singleton, Expose.On("api"), ct),
                    () => node.TryCreateServiceAsync<INodeV5Counter>(Activate, RpcLifetime.Singleton, Expose.On("api"), ct))
                : new(useTry, () => node.CreateServiceAsync<INodeV5Counter>(Instance, Expose.On("api"), ct),
                    () => node.TryCreateServiceAsync<INodeV5Counter>(Instance, Expose.On("api"), ct));

        internal ChangeWrite<ChangeReceipt> Replace(CounterService service, string condition, RpcChangeRevision stamp,
            bool useTry, CancellationToken ct)
        {
            long? number = condition == "number" ? stamp.Revision : null;
            const RpcLifetime lifetime = RpcLifetime.Singleton;
            if (factory)
                return condition == "stamp"
                    ? new(useTry, () => service.ReplaceServiceAsync(Activate, lifetime, stamp, ct),
                        () => service.TryReplaceServiceAsync(Activate, lifetime, stamp, ct))
                    : new(useTry, () => service.ReplaceServiceAsync(Activate, lifetime, number, ct),
                        () => service.TryReplaceServiceAsync(Activate, lifetime, number, ct));
            return condition == "stamp"
                ? new(useTry, () => service.ReplaceServiceAsync(Instance, stamp, ct),
                    () => service.TryReplaceServiceAsync(Instance, stamp, ct))
                : new(useTry, () => service.ReplaceServiceAsync(Instance, number, ct),
                    () => service.TryReplaceServiceAsync(Instance, number, ct));
        }
    }

    private static ChangeWrite<ChangeReceipt> SingleRemoval(CounterService service, string condition,
        RpcChangeRevision stamp, bool useTry, CancellationToken ct)
    {
        long? number = condition == "number" ? stamp.Revision : null;
        return condition == "stamp"
            ? new(useTry, () => service.RemoveServiceAsync(stamp, ct), () => service.TryRemoveServiceAsync(stamp, ct))
            : new(useTry, () => service.RemoveServiceAsync(number, ct), () => service.TryRemoveServiceAsync(number, ct));
    }
}
