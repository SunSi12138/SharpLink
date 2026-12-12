using System.Diagnostics.CodeAnalysis;

namespace SharpLink.Abstractions;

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

/// <summary>Discovers existing typed interceptor registries without probing throwing properties.</summary>
public static class SharpLinkTypedInterceptorRegistryExtensions
{
    /// <summary>Gets a Client's existing typed registry when its implementation exposes the capability.</summary>
    public static bool TryGetTypedInterceptors(
        this ISharpLinkClient client,
        [NotNullWhen(true)] out SharpLinkInterceptorRegistry? registry)
    {
        ArgumentNullException.ThrowIfNull(client);
        return TryGetRegistry(client, out registry);
    }

    /// <summary>Gets a Server's existing typed registry when its implementation exposes the capability.</summary>
    public static bool TryGetTypedInterceptors(
        this ISharpLinkServer server,
        [NotNullWhen(true)] out SharpLinkInterceptorRegistry? registry)
    {
        ArgumentNullException.ThrowIfNull(server);
        return TryGetRegistry(server, out registry);
    }

    private static bool TryGetRegistry(object owner, [NotNullWhen(true)] out SharpLinkInterceptorRegistry? registry)
    {
        registry = (owner as ISharpLinkTypedInterceptorRegistryProvider)?.TypedInterceptors;
        return registry is not null;
    }
}
