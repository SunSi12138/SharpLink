using System.Reflection;

namespace SharpLink.Abstractions.Generated;

/// <summary>Resolves the immutable Codec provider owned by one generated RPC Contract assembly.</summary>
public interface IRpcContractCodecProviderResolver
{
    /// <summary>Gets the Codec provider bound to <paramref name="ownerAssembly"/>.</summary>
    IRpcCodecProvider GetContractCodecProvider(Assembly ownerAssembly);
}
