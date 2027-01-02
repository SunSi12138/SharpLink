using System.Reflection;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    // Pause after loading the generated service's external contract dependency.
    private sealed class ModuleChangeManifest(ISharpLinkGeneratedAssemblyManifest source,
        Func<IReadOnlyList<string>>? dependencies = null)
        : ISharpLinkGeneratedAssemblyManifest
    {
        internal Action? Preparing;
        internal int Reads;

        public int ApiVersion => source.ApiVersion;
        public int ProtocolVersion => source.ProtocolVersion;
        public string GeneratorVersion => source.GeneratorVersion;
        public Assembly OwnerAssembly
        {
            get { Interlocked.Increment(ref Reads); return source.OwnerAssembly; }
        }
        public RpcHash128 RpcAssemblyHash => source.RpcAssemblyHash;
        public string CompileTimeDescriptor => source.CompileTimeDescriptor;
        public IReadOnlyList<IRpcGeneratedCodecFactory> Codecs => source.Codecs;
        public IReadOnlyList<IRpcGeneratedCodecFactory> ContractCodecs => source.ContractCodecs;
        public IReadOnlyList<string> Dependencies => dependencies?.Invoke() ?? source.Dependencies;
        public IReadOnlyList<string> ContractDependencies => source.ContractDependencies;
        public IReadOnlyList<SharpLinkGeneratedContractDescriptor> Contracts => source.Contracts;
        public IReadOnlyList<SharpLinkGeneratedServiceDescriptor> Services => new ServiceList(source.Services, this);

        private sealed class ServiceList(IReadOnlyList<SharpLinkGeneratedServiceDescriptor> services,
            ModuleChangeManifest owner) : IReadOnlyList<SharpLinkGeneratedServiceDescriptor>
        {
            public int Count => services.Count;
            public SharpLinkGeneratedServiceDescriptor this[int index] => services[index];
            System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
            public IEnumerator<SharpLinkGeneratedServiceDescriptor> GetEnumerator()
            {
                foreach (var service in services) yield return service;
                Interlocked.Exchange(ref owner.Preparing, null)?.Invoke();
            }
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_imports")]
    private static extern ref HashSet<RpcModule> ModuleImports(SharpLinkNode node);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_directory")]
    private static extern ref Dictionary<long, RpcRegistration> ModuleDirectory(SharpLinkNode node);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_history")]
    private static extern ref Queue<ChangeReceipt> ModuleHistory(SharpLinkNode node);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_holders")]
    private static extern ref Lock ModuleHolders(ModuleAssets assets);

    private static void CheckModuleOwners(SharpLinkNode node, params RpcModule[] owners)
    {
        lock (NodeChangeGate(node))
            Check(ModuleImports(node).Count == owners.Length && ModuleImports(node).SetEquals(owners) &&
                owners.All(owner => owner.Assets != null) && ModuleDirectory(node).Count == 0 &&
                ModuleHistory(node).Count == 0, "Wrong import owners or unexpected service publication.");
    }

    private static void RecordModuleUsage(string step, RpcModuleUsage usage)
        => ChangeJournal.Current?.Step(step, new
        {
            usage.Imports,
            usage.Dependents,
            usage.Services,
            usage.Operations,
            usage.UnloadBlocker
        });

    private static void CheckModuleGraph(ModuleAssets graph, int imports, int dependents = 0, int operations = 0)
    {
        var usage = new RpcModuleUsage(imports, dependents, 0, operations);
        var count = imports + dependents + operations;
        Check(graph.Usage == usage && graph.References == count &&
            graph.Usage.UnloadBlocker == (count == 0 ? (RpcChangeCode?)null : RpcChangeCode.InUse) &&
            (count == 0 ? graph.Items.Count == 0 : graph.Items[graph.Owner] == graph),
            $"Expected {usage}, found {graph.Usage} with {graph.References} references.");
    }

    // Both public methods return synchronously. Hold the reference counter of
    // a graph whose Release follows the directory change, then wait for that
    // exact change. Use a bounded try-lock loop until the writer leaves the gate.
    private static void BeforeModuleReturn(SharpLinkNode node, ModuleAssets releasing, Action resume,
        Func<bool> committed, Action interrupt)
    {
        var gate = NodeChangeGate(node);
        lock (ModuleHolders(releasing))
        {
            ChangeJournal.Current?.Step("resumeForCommit");
            resume();
            Check(SpinWait.SpinUntil(() =>
            {
                if (!gate.TryEnter()) return false;
                try { return committed(); }
                finally { gate.Exit(); }
            }, TimeSpan.FromSeconds(10)), "Module ownership did not change before cleanup.");
            ChangeJournal.Current?.Step("ownershipChanged");
            interrupt();
        }
    }
}
