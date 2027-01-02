using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.Loader;

namespace SharpLink.Abstractions.Generated;

/// <summary>Identifies the single source-generated SharpLink manifest in an assembly.</summary>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = false)]
public sealed class SharpLinkGeneratedAssemblyManifestAttribute : Attribute
{
    /// <summary>Declares the exact generated ABI and schema format for this assembly.</summary>
    public SharpLinkGeneratedAssemblyManifestAttribute(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)]
        Type manifestType,
        int apiVersion,
        int protocolVersion,
        string generatorVersion,
        string abiIdentity,
        int schemaVersion)
    {
        ManifestType = manifestType ?? throw new ArgumentNullException(nameof(manifestType));
        ApiVersion = apiVersion;
        ProtocolVersion = protocolVersion;
        GeneratorVersion = generatorVersion ?? throw new ArgumentNullException(nameof(generatorVersion));
        AbiIdentity = abiIdentity ?? throw new ArgumentNullException(nameof(abiIdentity));
        SchemaVersion = schemaVersion;
    }

    /// <summary>Gets the declared schema format. Missing stamps are rejected before activation.</summary>
    public int SchemaVersion { get; }

    /// <summary>Gets the generated manifest implementation type.</summary>
    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)]
    public Type ManifestType { get; }

    /// <summary>Gets the declared generated API version, or zero for a legacy locator.</summary>
    public int ApiVersion { get; }

    /// <summary>Gets the declared wire protocol version, or zero for a legacy locator.</summary>
    public int ProtocolVersion { get; }

    /// <summary>Gets the declared Generator version, or <see langword="null"/> for a legacy locator.</summary>
    public string? GeneratorVersion { get; }

    /// <summary>Gets the exact generated ABI identity, or <see langword="null"/> for an older locator.</summary>
    public string? AbiIdentity { get; }
}

/// <summary>Describes one generated RPC method for compatibility and conflict validation.</summary>
public sealed record SharpLinkGeneratedMethodDescriptor(
    string Name,
    string RequestSchema,
    string ResponseSchema,
    string Fingerprint,
    RpcMethodDescriptor Invocation)
{
    /// <summary>Gets the high 64 bits of the generated RPC method hash, including final payload codec identities.</summary>
    public ulong SignatureHash { get; init; }

    /// <summary>
    /// Gets the static codec signature when it differs from the discovery signature.
    /// Optional tagged references can have stricter projections than the CLR codec.
    /// </summary>
    public ulong? NativeSignatureHash { get; init; }

    internal ulong NativeBinding => NativeSignatureHash ?? SignatureHash;

    /// <summary>Gets the generated method identifier from the invocation facts.</summary>
    public long MethodId => Invocation.MethodId;

    /// <summary>Gets the RPC shape from the invocation facts.</summary>
    public RpcMethodKind Kind => Invocation.Kind;

    /// <summary>Gets the cancellation capability from the invocation facts.</summary>
    public bool SupportsCancellation => Invocation.SupportsCancellation;
}

/// <summary>Describes the contract-owned generated artifacts in one assembly.</summary>
public sealed record SharpLinkGeneratedContractDescriptor(
    Type ContractType,
    string ContractName,
    long ContractId,
    string Fingerprint,
    IReadOnlyList<SharpLinkGeneratedMethodDescriptor> Methods,
    Func<IRpcContractChannel, IRpcCodecProvider, object> ProxyFactory,
    Func<IRpcCodecProvider, IRpcStub> StubFactory);

/// <summary>Describes one service-owned generated activator.</summary>
public sealed record SharpLinkGeneratedServiceDescriptor(
    Type ContractType,
    Type ImplementationType,
    string ContractName,
    string ImplementationName,
    long ContractId,
    string Fingerprint,
    SharpLinkServiceLifetime Lifetime,
    IReadOnlyList<Type> Dependencies,
    Func<IServiceProvider, object> Activator);

/// <summary>Provides all artifacts generated for one owner assembly.</summary>
public interface ISharpLinkGeneratedAssemblyManifest
{
    /// <summary>Gets the manifest API version understood by the runtime.</summary>
    int ApiVersion { get; }

    /// <summary>Gets the on-wire protocol version described by this manifest.</summary>
    int ProtocolVersion { get; }

    /// <summary>Gets the source-generator version.</summary>
    string GeneratorVersion { get; }

    /// <summary>Gets the assembly that owns this manifest.</summary>
    Assembly OwnerAssembly { get; }

    /// <summary>Gets the deterministic identity of the complete RPC-visible semantic graph.</summary>
    RpcHash128 RpcAssemblyHash => default;

    /// <summary>Gets the canonical compile-time descriptor used by downstream analyzers.</summary>
    string CompileTimeDescriptor { get; }

    /// <summary>Gets contract-owned proxy and stub descriptors.</summary>
    IReadOnlyList<SharpLinkGeneratedContractDescriptor> Contracts { get; }

    /// <summary>Gets service-owned generated activator descriptors.</summary>
    IReadOnlyList<SharpLinkGeneratedServiceDescriptor> Services { get; }

    /// <summary>Gets generated Codec factories owned by this assembly's normal/global graph.</summary>
    IReadOnlyList<IRpcGeneratedCodecFactory> Codecs { get; }

    /// <summary>
    /// Gets the final immutable RPC Codec graph owned by this Contract assembly generation.
    /// Every RPC interface in the assembly consumes this same closed-Type binding table.
    /// Custom manifests with no RPC Codec policy may omit this member and receive an empty graph.
    /// </summary>
    IReadOnlyList<IRpcGeneratedCodecFactory> ContractCodecs => Array.Empty<IRpcGeneratedCodecFactory>();

    /// <summary>Gets generated-module dependencies required outside the RPC-only Codec graph.</summary>
    IReadOnlyList<string> Dependencies { get; }

    /// <summary>
    /// Gets generated-module dependencies required only by this Contract assembly's final RPC Codec graph.
    /// Dependency-only views may hide this closure until the assembly itself is routed as a Contract root.
    /// </summary>
    IReadOnlyList<string> ContractDependencies => Array.Empty<string>();
}

/// <summary>Defines generated manifest compatibility constants for the current SharpLink release line.</summary>
public static class SharpLinkGeneratedManifestVersions
{
    /// <summary>Generated contract ABI with automatic route binding and opt-in schema manifests.</summary>
    public const int Api = GeneratedContractVersion.Api;

    /// <summary>Exact generator ABI identity, checked before manifest construction.</summary>
    public const string AbiIdentity = GeneratedContractVersion.AbiIdentity;

    /// <summary>Protocol version of the generated contract.</summary>
    public const int Protocol = GeneratedContractVersion.Protocol;

    /// <summary>Current protocol minor version advertised in Hello.</summary>
    public const ushort ProtocolMinor = GeneratedContractVersion.MinorVersion;

    /// <summary>Lowest supported protocol minor version.</summary>
    public const ushort MinimumCompatibleMinor = GeneratedContractVersion.MinimumCompatibleMinorVersion;

    /// <summary>Format of the discoverable schema carried by a generated manifest.</summary>
    public const int Schema = GeneratedContractVersion.Schema;
}

/// <summary>
/// Stores bounded weak references to generated manifests. Each generated assembly anchors
/// its own manifest; this catalog therefore does not keep a collectible load context alive.
/// This is a generated bootstrap entry point. Application code registers assemblies through
/// the Client/Server assembly registry; adding a catalog entry does not mutate a built runtime.
/// </summary>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public static class SharpLinkGeneratedAssemblyCatalog
{
    private const int MaximumEntries = 16_384;
    private static readonly Lock Gate = new();
    private static readonly List<WeakReference<ISharpLinkGeneratedAssemblyManifest>> Entries = [];

    /// <summary>Adds a generated manifest without taking process-lifetime ownership of it.</summary>
    public static void Register(ISharpLinkGeneratedAssemblyManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        lock (Gate)
        {
            for (var index = Entries.Count - 1; index >= 0; index--)
            {
                if (!Entries[index].TryGetTarget(out var existing))
                {
                    Entries.RemoveAt(index);
                    continue;
                }

                if (ReferenceEquals(existing, manifest))
                    return;
            }

            if (Entries.Count >= MaximumEntries)
            {
                throw new InvalidOperationException(
                    $"The generated manifest catalog reached its safety limit of {MaximumEntries} live entries.");
            }

            var weakManifest = new WeakReference<ISharpLinkGeneratedAssemblyManifest>(manifest);
            Entries.Add(weakManifest);
            var loadContext = AssemblyLoadContext.GetLoadContext(manifest.OwnerAssembly);
            if (loadContext?.IsCollectible == true)
                loadContext.Unloading += _ => Remove(weakManifest);
        }
    }

    /// <summary>Creates a strong, point-in-time snapshot for one client or server.</summary>
    public static IReadOnlyList<ISharpLinkGeneratedAssemblyManifest> CreateSnapshot()
    {
        lock (Gate)
        {
            var snapshot = new List<ISharpLinkGeneratedAssemblyManifest>(Entries.Count);
            for (var index = Entries.Count - 1; index >= 0; index--)
            {
                if (Entries[index].TryGetTarget(out var manifest))
                    snapshot.Add(manifest);
                else
                    Entries.RemoveAt(index);
            }
            return snapshot;
        }
    }

    private static void Remove(WeakReference<ISharpLinkGeneratedAssemblyManifest> manifest)
    {
        lock (Gate)
        {
            Entries.Remove(manifest);
            for (var index = Entries.Count - 1; index >= 0; index--)
            {
                if (!Entries[index].TryGetTarget(out _))
                    Entries.RemoveAt(index);
            }
        }
    }
}
