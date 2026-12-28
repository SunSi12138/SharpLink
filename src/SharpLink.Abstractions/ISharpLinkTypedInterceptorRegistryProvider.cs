namespace SharpLink.Abstractions.Capabilities;

/// <summary>Exposes an existing runtime-owned typed interceptor registry.</summary>
/// <remarks>
/// A client, server, or decorator may opt in by returning the registry already used by its underlying runtime.
/// This capability discovers or forwards an existing registry; it does not create an interceptor pipeline.
/// </remarks>
public interface ISharpLinkTypedInterceptorRegistryProvider
{
    /// <summary>Gets the existing runtime-owned registry.</summary>
    SharpLinkInterceptorRegistry TypedInterceptors { get; }
}
