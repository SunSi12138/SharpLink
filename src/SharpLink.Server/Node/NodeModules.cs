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

// Every assembly owns a provider and retains only its direct dependencies. The
// lookup table projects their closure, never a backlink to an importing graph.
internal sealed class ModuleAssets(ISharpLinkGeneratedAssemblyManifest manifest, object preparation) : IDisposable
{
    internal readonly Assembly Owner = manifest.OwnerAssembly;
    internal readonly ISharpLinkGeneratedAssemblyManifest Manifest = manifest;
    internal readonly object Preparation = preparation;
    internal readonly Dictionary<Assembly, ModuleAssets> Items = new(ReferenceEqualityComparer.Instance);
    internal IRpcCodecProvider Provider { get; private set; } = null!;
    private readonly HashSet<ModuleAssets> _dependencies = [];
    private RpcGeneratedManifestRegistration? _registration;
    private RpcCodecProvider? _provider;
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
    internal void Borrow(ModuleAssets dependency)
    {
        if (_dependencies.Add(dependency)) dependency.Retain(ModuleHolder.Dependency);
    }

    internal void Bind(SharpLinkRuntimeContext context, bool frozen)
    {
        if (!frozen) _provider = context.CreateModuleProvider();
        foreach (var dependency in _dependencies) Attach(dependency);
        if (_provider == null) Provider = context.GetManifestCodecProvider(Owner);
        else
        {
            _registration = SharpLinkRuntimeContext.PrepareModuleManifest(Manifest, _provider);
            Provider = RpcGeneratedCodecResolver.GetProvider(_registration);
        }
        Items.Add(Owner, this);

        void Attach(ModuleAssets dependency)
        {
            if (Items.TryGetValue(dependency.Owner, out var current))
            {
                if (current != dependency)
                    throw new RpcChangeException(RpcChangeCode.Conflict, "A dependency changed during preparation.");
                return;
            }
            // A referenced codec must see its own providers before validation.
            foreach (var child in dependency._dependencies) Attach(child);
            if (_provider != null && dependency._registration != null)
                SharpLinkRuntimeContext.AttachModuleDependency(_provider, dependency._registration);
            Items.Add(dependency.Owner, dependency);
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
        try { _registration?.Dispose(); }
        catch (Exception error) { (errors ??= []).Add(error); }
        try { _provider?.Dispose(); }
        catch (Exception error) { (errors ??= []).Add(error); }
        foreach (var dependency in _dependencies)
        {
            try { dependency.Release(ModuleHolder.Dependency); }
            catch (Exception error) { (errors ??= []).Add(error); }
        }
        _dependencies.Clear();
        Items.Clear();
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
            var current = FindModule(assembly);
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

    // Only explicit imports and their dependency closures grant proxy rights.
    // Always return the exact owner, even when reached through a consumer.
    private ModuleAssets? FindImport(Assembly assembly)
    {
        foreach (var lease in _imports)
            if (lease.Assets!.Items.TryGetValue(assembly, out var assets)) return assets;
        return null;
    }

    // Service publications also own complete module graphs, but do not grant
    // proxy rights. Look through live generations only while preparing or
    // committing a module. A static single-service stub has no dependency graph.
    private ModuleAssets? FindModule(Assembly assembly, bool includeServices = true)
    {
        var imported = FindImport(assembly);
        if (imported != null || !includeServices) return imported;
        foreach (var (id, owner) in _directory)
        {
            var primary = owner.Primary[id];
            if ((owner is RpcServiceGroup || primary.ReusedImport) &&
                primary.Assets.Items.TryGetValue(assembly, out var assets)) return assets;
            if (owner.Staged?[id] is { } staged && (owner is RpcServiceGroup || staged.ReusedImport) &&
                staged.Assets.Items.TryGetValue(assembly, out assets)) return assets;
        }
        return null;
    }

    private void ValidateImports(ModuleAssets assets, bool reusedImport, bool includeServices = true)
    {
        if (reusedImport)
        {
            if (FindModule(assets.Owner, includeServices) != assets) throw Conflict();
            return;
        }
        // A private owner must still be absent. A borrowed owner must still be
        // visible as that exact generation. The token holds no graph references.
        foreach (var (assembly, owner) in assets.Items)
        {
            var expected = owner.Preparation == assets.Preparation ? null : owner;
            if (FindModule(assembly, includeServices) != expected) throw Conflict();
        }
    }

    private ModuleAssets LoadAssets(Assembly root, out bool reusedImport, bool requireStatic = false)
    {
        lock (_gate)
        {
            var current = FindModule(root, includeServices: !requireStatic);
            reusedImport = current != null;
            if (current != null) return current.Retain();
        }
        var preparation = new object();
        var prepared = new Dictionary<Assembly, ModuleAssets>(ReferenceEqualityComparer.Instance);
        var path = new Stack<Assembly>();
        return Load(root);

        ModuleAssets Load(Assembly owner)
        {
            if (prepared.TryGetValue(owner, out var existing)) return existing.Retain();
            if (path.Contains(owner))
                throw new RpcChangeException(RpcChangeCode.InvalidManifest,
                    $"Cyclic module dependency: {string.Join(" -> ", path.Reverse().Append(owner).Select(a => a.FullName))}");
            if (!ReferenceEquals(root, owner))
            {
                lock (_gate)
                {
                    if (FindModule(owner) is { } imported)
                    {
                        prepared.Add(owner, imported);
                        return imported.Retain();
                    }
                }
            }

            var manifest = _staticManifests.FirstOrDefault(x => ReferenceEquals(x.OwnerAssembly, owner));
            var frozen = manifest != null;
            if (manifest == null)
            {
                if (requireStatic)
                    throw new RpcChangeException(RpcChangeCode.NotFound, "Import the generated contract assembly first.");
                var result = SharpLinkAssemblyManifestLoader.TryLoad(owner, out manifest);
                if (!result.Succeeded || manifest == null)
                    throw new RpcChangeException(result.Error?.Code == SharpLinkAssemblyRegistrationErrorCode.PlatformNotSupported
                        ? RpcChangeCode.PlatformNotSupported : RpcChangeCode.InvalidManifest, result.Error?.Message ?? "Missing manifest.");
            }

            var assets = new ModuleAssets(manifest, preparation);
            try
            {
                // An instance registration needs only its own frozen descriptor.
                // Assembly groups also need external contracts of static services.
                if (!requireStatic)
                {
                    path.Push(owner);
                    foreach (var assembly in Dependencies(manifest))
                    {
                        if (ReferenceEquals(assembly, owner)) continue;
                        using var dependency = Load(assembly);
                        assets.Borrow(dependency);
                    }
                    path.Pop();
                }
                assets.Bind(RuntimeContext, frozen);
                prepared.Add(owner, assets);
                return assets;
            }
            catch { assets.Release(); throw; }
        }
    }

    private static IEnumerable<Assembly> Dependencies(ISharpLinkGeneratedAssemblyManifest manifest)
    {
        foreach (var identity in manifest.Dependencies.Concat(manifest.ContractDependencies))
            yield return SharpLinkGeneratedDependencyBinding.Resolve(manifest.OwnerAssembly, identity)
                ?? throw new RpcChangeException(RpcChangeCode.InvalidManifest, $"Missing dependency {identity}.");
        if (manifest is ISharpLinkReferencedCodecDependencyManifest referenced)
            foreach (var dependency in referenced.ReferencedCodecDependencies)
                yield return dependency.TargetType.Assembly;
        foreach (var service in manifest.Services) yield return service.ContractType.Assembly;
    }

    internal ModuleAssets? PinModule(ModuleAssets? assets)
    {
        if (assets == null) return null;
        lock (_gate)
        {
            if (FindImport(assets.Owner) != assets)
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
        lock (_gate) assets = FindImport(type.Assembly)?.Retain();
        if (assets == null)
            throw new RpcChangeException(RpcChangeCode.NotFound, "No manifest for this contract generation.");
        try { return (FindContract(assets.Manifest, type), assets.Provider); }
        catch { assets.Release(); assets = null; throw; }
    }

    private static SharpLinkGeneratedContractDescriptor FindContract(ISharpLinkGeneratedAssemblyManifest manifest, Type type)
        => manifest.Contracts.SingleOrDefault(x => x.ContractType == type)
            ?? throw new RpcChangeException(RpcChangeCode.NotFound, $"Generated contract '{type}' was not found.");
}
