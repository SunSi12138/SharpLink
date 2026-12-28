using System.Diagnostics.CodeAnalysis;
using SharpLink.Abstractions.Capabilities;

namespace SharpLink.Abstractions;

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
