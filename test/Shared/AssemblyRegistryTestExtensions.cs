global using static SharpLink.Testing.AssemblyRegistryTestExtensions;
using System.Reflection;

namespace SharpLink.Testing;

// Shared only by the in-tree unit and integration fixtures. Tests that exercise dynamic
// endpoints must fail on a missing capability and see the registry's actual result.
internal static class AssemblyRegistryTestExtensions
{
    internal static ISharpLinkAssemblyRegistry RequireRegistry(this IAsyncDisposable endpoint)
        => endpoint as ISharpLinkAssemblyRegistry ??
            throw new InvalidOperationException("The test endpoint must support dynamic assemblies.");

    internal static SharpLinkAssemblyRegistrationResult RegisterAssembly(
        this ISharpLinkClient client, Assembly assembly)
        => client.RequireRegistry().RegisterAssembly(assembly);

    internal static SharpLinkAssemblyRegistrationResult RegisterAssembly(
        this ISharpLinkServer server, Assembly assembly)
        => server.RequireRegistry().RegisterAssembly(assembly);

    internal static ValueTask<SharpLinkAssemblyUnregisterResult> UnregisterAssemblyAsync(
        this ISharpLinkClient client, Assembly assembly,
        TimeSpan gracefulTimeout, CancellationToken cancellationToken = default)
        => client.RequireRegistry().UnregisterAssemblyAsync(assembly, gracefulTimeout, cancellationToken);

    internal static ValueTask<SharpLinkAssemblyUnregisterResult> UnregisterAssemblyAsync(
        this ISharpLinkServer server, Assembly assembly,
        TimeSpan gracefulTimeout, CancellationToken cancellationToken = default)
        => server.RequireRegistry().UnregisterAssemblyAsync(assembly, gracefulTimeout, cancellationToken);

    internal static ValueTask<SharpLinkAssemblyReplacementResult> ReplaceAssemblyAsync(
        this ISharpLinkClient client, Assembly oldAssembly, Assembly newAssembly,
        TimeSpan gracefulTimeout, CancellationToken cancellationToken = default)
        => client.RequireRegistry().ReplaceAssemblyAsync(oldAssembly, newAssembly, gracefulTimeout, cancellationToken);

    internal static ValueTask<SharpLinkAssemblyReplacementResult> ReplaceAssemblyAsync(
        this ISharpLinkServer server, Assembly oldAssembly, Assembly newAssembly,
        TimeSpan gracefulTimeout, CancellationToken cancellationToken = default)
        => server.RequireRegistry().ReplaceAssemblyAsync(oldAssembly, newAssembly, gracefulTimeout, cancellationToken);
}
