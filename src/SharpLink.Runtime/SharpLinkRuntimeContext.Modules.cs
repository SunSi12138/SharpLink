namespace SharpLink.Runtime;

public sealed partial class SharpLinkRuntimeContext
{
    // Dynamic DTO resolution must see the exact dependency graph being
    // prepared. The base context and other Node instances remain unchanged.
    internal RpcCodecProvider CreateModuleProvider()
    {
        var provider = new RpcCodecProvider(_options.MaxPooledDtoSnapshotBytes);
        provider.PublishGeneratedRegistrations(CreateGeneratedCodecSnapshot());
        return provider;
    }

    internal static RpcGeneratedManifestRegistration PrepareModuleManifest(
        ISharpLinkGeneratedAssemblyManifest manifest, RpcCodecProvider provider)
    {
        SharpLinkGeneratedManifestCompatibility.ThrowIfIncompatible(manifest);
        SharpLinkGeneratedManifestStructureValidator.Validate(manifest);
        var registration = RpcGeneratedManifestRegistration.Create(manifest, provider);
        try
        {
            AttachModuleDependency(provider, registration);
            return registration;
        }
        catch { registration.Dispose(); throw; }
    }

    internal static void AttachModuleDependency(RpcCodecProvider provider, RpcGeneratedManifestRegistration registration)
    {
        var next = new Dictionary<Type, RpcGeneratedCodecRegistration>(provider.CreateGeneratedRegistrationSnapshot());
        foreach (var (type, codec) in registration.Codecs)
        {
            if (!next.TryAdd(type, codec) && !HasSameGeneratedCodecIdentity(next[type].Factory, codec.Factory))
                throw new InvalidOperationException($"Inconsistent module codec for '{type}'.");
        }
        ValidateReferencedCodecDependencies([registration], next);
        provider.PublishGeneratedRegistrations(next);
    }
}
