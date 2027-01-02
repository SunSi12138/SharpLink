using System.Reflection;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    // Keep the original generated contracts and stubs. Only this node sees these
    // two singleton activators and the one-shot barrier on the last stub.
    private sealed class GroupManifest : ISharpLinkGeneratedAssemblyManifest
    {
        private readonly ISharpLinkGeneratedAssemblyManifest _source = InitializedManifest(typeof(INodeV5Counter).Assembly);
        private readonly SharpLinkGeneratedContractDescriptor[] _contracts;
        private readonly SharpLinkGeneratedServiceDescriptor[] _services;
        internal Action? PreparingCounter;
        internal int Reads;

        internal GroupManifest()
        {
            var sibling = _source.Contracts.Single(x => x.ContractType == typeof(INodeV5OutputLifecycle));
            var counter = _source.Contracts.Single(x => x.ContractType == typeof(INodeV5Counter));
            _contracts = [sibling, counter with
            {
                StubFactory = provider =>
                {
                    var stub = counter.StubFactory(provider);
                    Interlocked.Exchange(ref PreparingCounter, null)?.Invoke();
                    return stub;
                }
            }];
            _services = [Service(sibling, typeof(OutputLifecycle), _ => new OutputLifecycle()),
                Service(counter, typeof(Counter), _ => new Counter(10))];
        }

        private static SharpLinkGeneratedServiceDescriptor Service(SharpLinkGeneratedContractDescriptor contract,
            Type implementation, Func<IServiceProvider, object> activate)
            => new(contract.ContractType, implementation, contract.ContractName, implementation.FullName!,
                contract.ContractId, contract.Fingerprint, SharpLinkServiceLifetime.Singleton, [], activate);

        internal long CounterId => _contracts[1].ContractId;
        internal long SiblingId => _contracts[0].ContractId;
        internal long StreamId => _contracts[1].Methods.Single(m => m.Name == nameof(INodeV5Counter.Count)).MethodId;
        public int ApiVersion => _source.ApiVersion;
        public int ProtocolVersion => _source.ProtocolVersion;
        public string GeneratorVersion => _source.GeneratorVersion;
        public Assembly OwnerAssembly => _source.OwnerAssembly;
        public RpcHash128 RpcAssemblyHash => _source.RpcAssemblyHash;
        public string CompileTimeDescriptor => _source.CompileTimeDescriptor;
        public IReadOnlyList<IRpcGeneratedCodecFactory> Codecs => [];
        public IReadOnlyList<string> Dependencies => [];
        public IReadOnlyList<SharpLinkGeneratedContractDescriptor> Contracts
        {
            get { Interlocked.Increment(ref Reads); return _contracts; }
        }
        public IReadOnlyList<SharpLinkGeneratedServiceDescriptor> Services
        {
            get { Interlocked.Increment(ref Reads); return _services; }
        }
    }

    private sealed class GroupTrial(CancellationToken guard) : IAsyncDisposable
    {
        internal readonly GroupManifest Manifest = new();
        internal readonly Counter Borrowed = new(30);
        internal SharpLinkNode Node { get; private set; } = null!;
        internal ModuleAssets Assets { get; private set; } = null!;
        internal long Id => Manifest.CounterId;
        internal long Sibling => Manifest.SiblingId;
        internal RpcServiceGroup Current => (RpcServiceGroup)DirectoryOwners(Node)[Id];
        internal int Publications => History(Node).Count;
        internal int Owners => DirectoryOwners(Node).Count;

        internal async Task Start()
        {
            Node = SharpLinkNode.CreateBuilder().Gateway("api").AllowAnonymous("api")
                .UseGeneratedManifests([Manifest]).Build();
            await Node.StartAsync(guard);
            // A shared import lets us count every temporary and generation reference,
            // including a rejected creation whose handle cannot be observed.
            Assets = (await Node.ImportModuleAsync(Manifest.OwnerAssembly, guard)).Assets!;
        }

        internal ChangeWrite<RpcServiceGroup> Create(bool viaTry, CancellationToken token)
            => new(viaTry, () => Node.CreateServiceAsync(Manifest.OwnerAssembly, Expose.On("api"), token),
                () => Node.TryCreateServiceAsync(Manifest.OwnerAssembly, Expose.On("api"), token));

        internal ChangeWrite<ChangeReceipt> Replace(RpcServiceGroup group, bool single, string condition,
            RpcChangeRevision stamp, bool viaTry, CancellationToken token)
        {
            var assembly = Manifest.OwnerAssembly;
            long? revision = condition == "number" ? stamp.Revision : null;
            if (single)
                return condition == "stamp"
                    ? new(viaTry, () => group.ReplaceServiceAsync<INodeV5Counter>(Borrowed, stamp, token),
                        () => group.TryReplaceServiceAsync<INodeV5Counter>(Borrowed, stamp, token))
                    : new(viaTry, () => group.ReplaceServiceAsync<INodeV5Counter>(Borrowed, revision, token),
                        () => group.TryReplaceServiceAsync<INodeV5Counter>(Borrowed, revision, token));
            return condition == "stamp"
                ? new(viaTry, () => group.ReplaceServiceAsync(assembly, stamp, token),
                    () => group.TryReplaceServiceAsync(assembly, stamp, token))
                : new(viaTry, () => group.ReplaceServiceAsync(assembly, revision, token),
                    () => group.TryReplaceServiceAsync(assembly, revision, token));
        }

        internal static ChangeWrite<ChangeReceipt> Remove(RpcServiceGroup group, string condition,
            RpcChangeRevision stamp, bool viaTry, CancellationToken token)
        {
            long? revision = condition == "number" ? stamp.Revision : null;
            return condition == "stamp"
                ? new(viaTry, () => group.RemoveServiceAsync(stamp, token), () => group.TryRemoveServiceAsync(stamp, token))
                : new(viaTry, () => group.RemoveServiceAsync(revision, token), () => group.TryRemoveServiceAsync(revision, token));
        }

        internal async Task DuringPreparation(Func<Task> write, Action interrupt)
        {
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var resume = new ManualResetEventSlim();
            Manifest.PreparingCounter = () =>
            {
                Check(!NodeChangeGate(Node).IsHeldByCurrentThread, "The node invoked the stub factory under its gate.");
                ChangeJournal.Current?.Step("stub.entered");
                ready.SetResult();
                resume.Wait(guard);
                ChangeJournal.Current?.Step("stub.resumed");
            };
            var writer = Task.Run(write);
            try
            {
                await Task.WhenAny(ready.Task, writer).WaitAsync(guard);
                Check(ready.Task.IsCompletedSuccessfully && !writer.IsCompleted &&
                    Assets.Usage.Operations == 1, "Preparation did not retain the graph before commit.");
                // A different thread must be able to enter the gate during the callback.
                Check(Node.GetChange(Guid.Empty) == null, "Unexpected empty operation ID.");
                ChangeJournal.Current?.Step("preparing", new { Assets.Usage.Operations, Assets.Usage.Services });
                interrupt();
                Check(!writer.IsCompleted, "The writer escaped its preparation barrier.");
            }
            finally
            {
                resume.Set();
                await writer.WaitAsync(guard);
            }
        }

        internal async Task<RpcServiceCall<INodeV5Counter>> HoldStream(ServiceGeneration generation)
        {
            // Take the same route and admission lease as native dispatch, without
            // a transport that could release it as a side effect of stopping.
            var lease = await Node.AcquireAsync<INodeV5Counter>(null, "api", null, "group-stream",
                Id, Manifest.StreamId, generation.Generation, guard);
            NodeTelemetry.Lease(1);
            try
            {
                await lease.ActivateAsync("group-stream");
                return lease;
            }
            catch { await lease.DisposeAsync(); throw; }
        }

        internal void CheckReceipt(RpcServiceGroup group, ChangeReceipt receipt, long revision, bool single = false)
        {
            long[] affected = single ? [Id] : [Id, Sibling];
            Check(receipt.OperationId != Guid.Empty && group.RegistrationId != Guid.Empty &&
                receipt.RevisionStamp == new RpcChangeRevision(Node.PublisherEpoch, group.RegistrationId, revision) &&
                ReferenceEquals(receipt, Node.GetChange(receipt.OperationId)) &&
                ReferenceEquals(receipt, Node.TryGetChange(receipt.OperationId).Value) &&
                receipt.AffectedContracts.Order().SequenceEqual(affected.Order()),
                "The historical operation, owner, revision or affected set changed.");
        }

        internal void CheckDirectory(RpcServiceGroup? group, int publications)
        {
            var owners = DirectoryOwners(Node);
            Check(History(Node).Count == publications && (group == null
                ? owners.Count == 0
                : owners.Count == 2 && owners[Id] == group && owners[Sibling] == group && group.Primary.Count == 2 &&
                  group.Removed == null && group.RevisionStamp == group.LastChange.RevisionStamp),
                "An extra write committed or a group was only partially visible.");
        }

        // Read only at barriers where no writer is mutating either collection.
        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_directory")]
        private static extern ref Dictionary<long, RpcRegistration> DirectoryOwners(SharpLinkNode node);
        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_history")]
        private static extern ref Queue<ChangeReceipt> History(SharpLinkNode node);

        internal async Task Finish()
        {
            await Node.DisposeAsync().AsTask().WaitAsync(guard);
            Check(Assets.Usage == default && Assets.References == 0 && Assets.Items.Count == 0 && Borrowed.Released == 0,
                $"A prepared graph leaked ({Assets.Usage}) or the borrowed override was disposed.");
            ChangeJournal.Current?.Step("nodeDisposed", new
            {
                Node.State,
                Assets.References,
                Items = Assets.Items.Count,
                BorrowedReleased = Borrowed.Released,
                Publications,
                Owners
            });
        }

        public async ValueTask DisposeAsync()
        {
            if (Node != null) await Node.DisposeAsync().AsTask().WaitAsync(guard);
            await Borrowed.DisposeAsync();
        }
    }
}
