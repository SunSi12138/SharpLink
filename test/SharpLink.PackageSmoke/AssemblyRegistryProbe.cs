using System.Net;
using System.Reflection;
using System.Runtime.Loader;
using SharpLink.Abstractions;
using SharpLink.Abstractions.Capabilities;
using SharpLink.Client;
using SharpLink.Server;

namespace SharpLink.PackageSmoke;

internal static class AssemblyRegistryProbe
{
    internal static async Task RunAsync(string path, CancellationToken ct)
    {
        // Build both owners before loading this separately compiled package consumer.
        // Two loads give distinct assembly identities with compatible contract IDs.
        await using var server = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback).Build();
        await using var client = SharpLinkClientBuilder.Create().DisableRequestTimeout().UseTcp("127.0.0.1", 1).Build();
        if (client is not ISharpLinkAssemblyRegistry clientRegistry ||
            server is not ISharpLinkAssemblyRegistry serverRegistry)
            throw new InvalidOperationException("Both built-in endpoints must expose an assembly registry.");

        path = Path.GetFullPath(path);
        var first = new AssemblyLoadContext("package-registration", isCollectible: true);
        var second = new AssemblyLoadContext("package-replacement", isCollectible: true);
        try
        {
            var original = first.LoadFromAssemblyPath(path);
            var replacement = second.LoadFromAssemblyPath(path);
            var grace = TimeSpan.FromSeconds(2);
            foreach (var registry in new[] { clientRegistry, serverRegistry })
            {
                ISharpLinkAssemblyRegistry restricted = new RestrictedRegistry(registry, original);
                var denied = restricted.RegisterAssembly(replacement);
                if (denied.Succeeded || denied.Error?.Code != SharpLinkAssemblyRegistrationErrorCode.InvalidObjectState)
                    throw new InvalidOperationException("An external registry could not report its rejection.");
                var added = restricted.RegisterAssembly(original);
                if (!added.Succeeded)
                    throw new InvalidOperationException($"Registration failed on {registry.GetType()}: {added.Error}");
                var update = await registry.ReplaceAssemblyAsync(original, replacement, grace, ct);
                if (!update.Succeeded || !update.ReferencesReleased)
                    throw new InvalidOperationException($"Replacement failed on {registry.GetType()}: {update}");
                var removed = await registry.UnregisterAssemblyAsync(replacement, grace, ct);
                if (!removed.ReferencesReleased || removed.RemainingCalls != 0 || removed.RemainingStreams != 0)
                    throw new InvalidOperationException($"Unload failed on {registry.GetType()}: {removed}");
            }
            Console.WriteLine("PACKAGE_ASSEMBLY_REGISTRY_PASS client+server register+replace+unregister");
        }
        finally
        {
            second.Unload();
            first.Unload();
        }
    }

    private sealed class RestrictedRegistry(ISharpLinkAssemblyRegistry inner, Assembly allowed) : ISharpLinkAssemblyRegistry
    {
        public SharpLinkAssemblyRegistrationResult RegisterAssembly(Assembly assembly)
        {
            if (assembly != allowed)
                return SharpLinkAssemblyRegistrationResult.Failure(new SharpLinkAssemblyRegistrationError(
                    SharpLinkAssemblyRegistrationErrorCode.InvalidObjectState, "Registration denied by the host."));
            var result = inner.RegisterAssembly(assembly);
            return result.Succeeded ? SharpLinkAssemblyRegistrationResult.Success() : result;
        }

        public ValueTask<SharpLinkAssemblyUnregisterResult> UnregisterAssemblyAsync(Assembly assembly,
            TimeSpan gracefulTimeout, CancellationToken cancellationToken = default)
            => inner.UnregisterAssemblyAsync(assembly, gracefulTimeout, cancellationToken);

        public ValueTask<SharpLinkAssemblyReplacementResult> ReplaceAssemblyAsync(Assembly oldAssembly,
            Assembly newAssembly, TimeSpan gracefulTimeout, CancellationToken cancellationToken = default)
            => inner.ReplaceAssemblyAsync(oldAssembly, newAssembly, gracefulTimeout, cancellationToken);
    }
}
