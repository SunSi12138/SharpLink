using System.Reflection;
using System.Runtime.CompilerServices;

namespace SharpLink;

/// <summary>A single explicit module reference. Publication requires a separate service registration.</summary>
public sealed class RpcModule : IAsyncDisposable
{
    private readonly SharpLinkNode _node;
    internal ModuleAssets? Assets;
    internal RpcModule(SharpLinkNode node, ModuleAssets assets) => (_node, Assets) = (node, assets);
    /// <summary>Releases this owner and waits for outstanding cleanup.</summary>
    public ValueTask DisposeAsync()
    {
        _node.DropModule(this);
        return ValueTask.CompletedTask;
    }
}

// References are local to the generation. Do not publish a speculative Codec
// graph to the context-wide registry or use assembly names as lookup keys.
internal sealed class ModuleAssets(SharpLinkRuntimeContext context)
{
    internal readonly Dictionary<Assembly, (ISharpLinkGeneratedAssemblyManifest Manifest, IRpcCodecProvider Provider)>
        Items = new(ReferenceEqualityComparer.Instance);
    internal readonly List<RpcGeneratedManifestRegistration> Owned = [];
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
            try { context.ReleaseEndpointManifest(Owned[i]); }
            catch (Exception error) { (errors ??= []).Add(error); }
        }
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
            if (requireStatic)
            {
                lock (_gate)
                {
                    var imported = _imports.Select(x => x.Assets!).FirstOrDefault(x => x.Items.ContainsKey(owner));
                    if (imported != null) manifest = imported.Items[owner].Manifest;
                }
                if (manifest == null)
                    throw new RpcChangeException(RpcChangeCode.NotFound, "Import the generated contract assembly first.");
            }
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
            foreach (var service in manifest.Services)
                if (!ReferenceEquals(service.ContractType.Assembly, owner)) Add(service.ContractType.Assembly);
            path.Pop();
            var registration = RuntimeContext.PrepareEndpointManifest(manifest);
            assets.Owned.Add(registration);
            assets.Items.Add(owner, (registration.Manifest, RpcGeneratedCodecResolver.GetProvider(registration)));
        }
    }

    internal (SharpLinkGeneratedContractDescriptor Contract, IRpcCodecProvider Provider) ResolveContract(Type type)
    {
        using var preparation = Prepare();
        var manifest = _staticManifests.FirstOrDefault(x => ReferenceEquals(x.OwnerAssembly, type.Assembly));
        if (manifest != null) return (FindContract(manifest, type), RuntimeContext.GetManifestCodecProvider(type.Assembly));
        lock (_gate)
        {
            foreach (var import in _imports)
                if (import.Assets!.Items.TryGetValue(type.Assembly, out var entry))
                    return (FindContract(entry.Manifest, type), entry.Provider);
        }
        throw new RpcChangeException(RpcChangeCode.NotFound, "No manifest for this contract generation.");
    }

    private static SharpLinkGeneratedContractDescriptor FindContract(ISharpLinkGeneratedAssemblyManifest manifest, Type type)
        => manifest.Contracts.SingleOrDefault(x => x.ContractType == type)
            ?? throw new RpcChangeException(RpcChangeCode.NotFound, $"Generated contract '{type}' was not found.");
}
