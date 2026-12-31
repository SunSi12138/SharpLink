using System.Reflection;
using System.Runtime.CompilerServices;

namespace SharpLink;

/// <summary>
/// Node-local holders of one module graph. Services include generations awaiting physical drain.
/// Operations include temporary preparations and proxy calls that still own the graph.
/// </summary>
public readonly record struct RpcModuleUsage(int Imports, int Dependents, int Services, int Operations)
{
    /// <summary>Whether the node still has a reason to retain these assets.</summary>
    public RpcChangeCode? UnloadBlocker => Imports + Dependents + Services + Operations == 0 ? null : RpcChangeCode.InUse;
}

/// <summary>A single explicit module reference. Publication requires a separate service registration.</summary>
public sealed class RpcModule : IAsyncDisposable
{
    private readonly SharpLinkNode _node;
    private readonly WeakReference<ModuleAssets> _observed;
    internal ModuleAssets? Assets;

    internal RpcModule(SharpLinkNode node, ModuleAssets assets)
    {
        _node = node;
        _observed = new(assets);
        Assets = assets.Retain(ModuleHolder.Import);
    }

    /// <summary>Reports outstanding holders even after this import is dropped, without rooting an unloaded plugin.</summary>
    public RpcModuleUsage Usage => _observed.TryGetTarget(out var assets) ? assets.Usage : default;

    /// <summary>Number of outstanding import, dependent graph, call and service references to this graph.</summary>
    public int ReferenceCount => Assets?.References ?? 0;

    /// <summary>Releases this owner and waits for outstanding cleanup.</summary>
    public ValueTask DisposeAsync()
    {
        _node.DropModule(this);
        return ValueTask.CompletedTask;
    }
}

internal enum ModuleHolder { Operation, Import, Dependency, Service }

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
    private readonly Lock _holders = new();
    private readonly int[] _counts = [1, 0, 0, 0];
    internal int References { get { lock (_holders) return _references; } }
    internal RpcModuleUsage Usage
    {
        get
        {
            lock (_holders)
                return new(_counts[(int)ModuleHolder.Import], _counts[(int)ModuleHolder.Dependency],
                    _counts[(int)ModuleHolder.Service], _counts[(int)ModuleHolder.Operation]);
        }
    }

    public void Dispose() => Release();
    internal void Borrow(ModuleAssets imported)
    {
        if (!Dependencies.Add(imported)) return;
        imported.Retain(ModuleHolder.Dependency);
        foreach (var (assembly, value) in imported.Items) Items.TryAdd(assembly, value);
        foreach (var registration in imported.Provider.CreateGeneratedRegistrationSnapshot().Values
            .Select(codec => codec.Owner).Distinct())
        {
            if (imported.Items.ContainsKey(registration.OwnerAssembly))
                SharpLinkRuntimeContext.AttachModuleDependency(Provider, registration);
        }
    }

    private int _references = 1;
    internal ModuleAssets Retain(ModuleHolder holder = ModuleHolder.Operation)
    {
        lock (_holders)
        {
            ObjectDisposedException.ThrowIf(_references == 0, this);
            _counts[(int)holder]++;
            _references++;
        }
        return this;
    }

    internal void Release(ModuleHolder holder = ModuleHolder.Operation)
    {
        lock (_holders)
        {
            if (_counts[(int)holder] == 0) throw new InvalidOperationException("Module reference already returned.");
            _counts[(int)holder]--;
            if (--_references != 0) return;
        }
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
            try { dependency.Release(ModuleHolder.Dependency); }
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
        using var candidate = LoadAssets(assembly, out var imported);
        lock (_gate)
        {
            CheckMutable(cancellationToken);
            // Another importer may have published this exact assembly while the private
            // graph was being prepared. Only the winner's graph enters the directory.
            var current = FindImport(assembly);
            if (imported && current != candidate) throw Conflict();
            if (current == null) ValidateImports(candidate, false);
            var lease = new RpcModule(this, current ?? candidate);
            _imports.Add(lease);
            return new(lease);
        }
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
        assets?.Release(ModuleHolder.Import);
    }

    // All three lookups run under the node lock. A retained graph stays physically
    // alive through preparation, but withdrawal must still invalidate its authority.
    private ModuleAssets? FindImport(Assembly assembly)
        => _imports.Select(item => item.Assets!).FirstOrDefault(graph => graph.Items.ContainsKey(assembly));

    private void ValidateImports(ModuleAssets assets, bool reusedImport)
    {
        if (reusedImport)
        {
            if (!_imports.Any(reference => reference.Assets == assets)) throw Conflict();
            return;
        }
        foreach (var dependency in assets.Dependencies)
            if (!_imports.Any(reference => reference.Assets == dependency)) throw Conflict();
        foreach (var registration in assets.Owned)
            if (FindImport(registration.OwnerAssembly) != null) throw Conflict();
    }

    private ModuleAssets LoadAssets(Assembly root, out bool reusedImport, bool requireStatic = false)
    {
        lock (_gate)
        {
            var current = FindImport(root);
            reusedImport = current != null;
            if (current != null) return current.Retain();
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
                    imported = FindImport(owner)?.Retain();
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
