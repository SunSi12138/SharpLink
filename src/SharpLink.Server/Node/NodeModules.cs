using System.Reflection;
using System.Runtime.CompilerServices;

namespace SharpLink;

/// <summary>A single explicit module reference. Publication requires a separate service registration.</summary>
public sealed class RpcModule : IAsyncDisposable
{
    private readonly SharpLinkNode _node;
    internal ModuleAssets? Assets;
    internal RpcModule(SharpLinkNode node, ModuleAssets assets) => (_node, Assets) = (node, assets);
    /// <summary>Number of outstanding import, dependent graph, call and service references to this graph.</summary>
    public int ReferenceCount => Assets?.References ?? 0;

    /// <summary>Releases this owner and waits for outstanding cleanup.</summary>
    public ValueTask DisposeAsync()
    {
        _node.DropModule(this);
        return ValueTask.CompletedTask;
    }
}

// References are local to the generation. Do not publish a speculative Codec
// graph to the context-wide registry or use assembly names as lookup keys.
internal sealed class ModuleAssets(SharpLinkRuntimeContext context) : IDisposable
{
    internal readonly Dictionary<Assembly, (ISharpLinkGeneratedAssemblyManifest Manifest, IRpcCodecProvider Provider)>
        Items = new(ReferenceEqualityComparer.Instance);
    internal readonly List<RpcGeneratedManifestRegistration> Owned = [];
    internal readonly HashSet<ModuleAssets> Dependencies = [];
    private RpcCodecProvider? _provider;
    internal RpcCodecProvider Provider => _provider ??= context.CreateModuleProvider();
    internal int References => Volatile.Read(ref _references);
    public void Dispose() => Release();
    internal void Borrow(ModuleAssets imported)
    {
        if (!Dependencies.Add(imported)) return;
        imported.Retain();
        foreach (var (assembly, value) in imported.Items) Items.TryAdd(assembly, value);
        foreach (var registration in imported.Provider.CreateGeneratedRegistrationSnapshot().Values
            .Select(codec => codec.Owner).Distinct())
        {
            if (imported.Items.ContainsKey(registration.OwnerAssembly))
                SharpLinkRuntimeContext.AttachModuleDependency(Provider, registration);
        }
    }

    private int _references = 1;
    internal ModuleAssets Retain()
    {
        Interlocked.Increment(ref _references);
        return this;
    }

    internal void Release()
    {
        if (Interlocked.Decrement(ref _references) != 0) return;
        List<Exception>? errors = null;
        for (var i = Owned.Count - 1; i >= 0; --i)
        {
            try { Owned[i].Dispose(); }
            catch (Exception error) { (errors ??= []).Add(error); }
        }
        try { _provider?.Dispose(); }
        catch (Exception error) { (errors ??= []).Add(error); }
        foreach (var dependency in Dependencies)
        {
            try { dependency.Release(); }
            catch (Exception error) { (errors ??= []).Add(error); }
        }
        Dependencies.Clear();
        Items.Clear();
        Owned.Clear();
        if (errors != null) throw new AggregateException(errors);
    }
}

public sealed partial class SharpLinkNode
{
    private readonly HashSet<RpcModule> _imports = [];
    private readonly IReadOnlyList<ISharpLinkGeneratedAssemblyManifest> _staticManifests;

    /// <summary>Acquires an independent reference to generated assets without publishing services.</summary>
    public ValueTask<RpcModule> ImportModuleAsync(Assembly assembly, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        cancellationToken.ThrowIfCancellationRequested();
        if (!RuntimeFeature.IsDynamicCodeSupported)
            throw new RpcChangeException(RpcChangeCode.PlatformNotSupported, "Use the static manifest in this runtime.");
        using var preparation = Prepare();
        var assets = LoadAssets(assembly);
        try
        {
            var lease = new RpcModule(this, assets);
            lock (_gate)
            {
                CheckMutable(cancellationToken);
                _imports.Add(lease);
            }
            return new(lease);
        }
        catch { assets.Release(); throw; }
    }

    internal void DropModule(RpcModule module)
    {
        ModuleAssets? assets;
        lock (_gate)
        {
            if (!_imports.Remove(module)) return;
            assets = module.Assets;
            module.Assets = null;
        }
        assets?.Release();
    }

    private ModuleAssets LoadAssets(Assembly root, bool requireStatic = false)
    {
        lock (_gate)
        {
            foreach (var imported in _imports)
                if (imported.Assets!.Items.ContainsKey(root)) return imported.Assets.Retain();
        }
        var assets = new ModuleAssets(RuntimeContext);
        var path = new Stack<Assembly>();
        try
        {
            Add(root);
            return assets;
        }
        catch { assets.Release(); throw; }

        void Add(Assembly owner)
        {
            if (assets.Items.ContainsKey(owner)) return;
            if (path.Contains(owner))
                throw new RpcChangeException(RpcChangeCode.InvalidManifest,
                    $"Cyclic module dependency: {string.Join(" -> ", path.Reverse().Append(owner).Select(a => a.FullName))}");
            var manifest = _staticManifests.FirstOrDefault(x => ReferenceEquals(x.OwnerAssembly, owner));
            if (manifest != null)
            {
                assets.Items.Add(owner, (manifest, RuntimeContext.GetManifestCodecProvider(owner)));
                return;
            }
            if (!ReferenceEquals(root, owner))
            {
                ModuleAssets? imported;
                lock (_gate)
                    imported = _imports.Select(x => x.Assets!).FirstOrDefault(x => x.Items.ContainsKey(owner))?.Retain();
                if (imported != null)
                {
                    try { assets.Borrow(imported); }
                    finally { imported.Release(); }
                    return;
                }
            }
            if (requireStatic) throw new RpcChangeException(RpcChangeCode.NotFound, "Import the generated contract assembly first.");
            if (manifest == null)
            {
                var result = SharpLinkAssemblyManifestLoader.TryLoad(owner, out manifest);
                if (!result.Succeeded || manifest == null)
                    throw new RpcChangeException(result.Error?.Code == SharpLinkAssemblyRegistrationErrorCode.PlatformNotSupported
                        ? RpcChangeCode.PlatformNotSupported : RpcChangeCode.InvalidManifest, result.Error?.Message ?? "Missing manifest.");
            }
            path.Push(owner);
            foreach (var identity in manifest.Dependencies.Concat(manifest.ContractDependencies))
            {
                var dependency = SharpLinkGeneratedDependencyBinding.Resolve(owner, identity)
                    ?? throw new RpcChangeException(RpcChangeCode.InvalidManifest, $"Missing dependency {identity}.");
                if (!ReferenceEquals(dependency, owner)) Add(dependency);
            }
            if (manifest is ISharpLinkReferencedCodecDependencyManifest referenced)
                foreach (var dependency in referenced.ReferencedCodecDependencies)
                    if (!ReferenceEquals(dependency.TargetType.Assembly, owner)) Add(dependency.TargetType.Assembly);
            foreach (var service in manifest.Services)
                if (!ReferenceEquals(service.ContractType.Assembly, owner)) Add(service.ContractType.Assembly);
            path.Pop();
            var registration = SharpLinkRuntimeContext.PrepareModuleManifest(manifest, assets.Provider);
            assets.Owned.Add(registration);
            assets.Items.Add(owner, (registration.Manifest, RpcGeneratedCodecResolver.GetProvider(registration)));
        }
    }

    internal ModuleAssets? PinModule(ModuleAssets? assets)
    {
        if (assets == null) return null;
        lock (_gate)
        {
            if (!_imports.Any(module => module.Assets == assets))
                throw new SharpLinkException(SharpLinkErrorCode.RouteRetired, "The proxy module has been withdrawn.");
            return assets.Retain();
        }
    }

    internal (SharpLinkGeneratedContractDescriptor Contract, IRpcCodecProvider Provider) ResolveContract(Type type)
    {
        var result = ResolveContract(type, out var assets);
        assets?.Release();
        return result;
    }

    internal (SharpLinkGeneratedContractDescriptor Contract, IRpcCodecProvider Provider) ResolveContract(Type type,
        out ModuleAssets? assets)
    {
        assets = null;
        using var preparation = Prepare();
        var manifest = _staticManifests.FirstOrDefault(x => ReferenceEquals(x.OwnerAssembly, type.Assembly));
        if (manifest != null) return (FindContract(manifest, type), RuntimeContext.GetManifestCodecProvider(type.Assembly));
        lock (_gate)
        {
            foreach (var import in _imports)
                if (import.Assets!.Items.TryGetValue(type.Assembly, out var entry))
                {
                    var contract = FindContract(entry.Manifest, type);
                    assets = import.Assets.Retain();
                    return (contract, entry.Provider);
                }
        }
        throw new RpcChangeException(RpcChangeCode.NotFound, "No manifest for this contract generation.");
    }

    private static SharpLinkGeneratedContractDescriptor FindContract(ISharpLinkGeneratedAssemblyManifest manifest, Type type)
        => manifest.Contracts.SingleOrDefault(x => x.ContractType == type)
            ?? throw new RpcChangeException(RpcChangeCode.NotFound, $"Generated contract '{type}' was not found.");
}
