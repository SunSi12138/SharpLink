using System.Reflection;
using SharpLink.Client;
using SharpLink.Server;

namespace SharpLink.UnitTests;

public sealed class InterceptorContinuationPoolTests
{
    [Test]
    public void ClientPipelineShouldUsePublishedGenerationWithoutLegacyContinuationState()
    {
        Ensure(
            typeof(SharpLinkClient).GetNestedType("ClientInterceptorGeneration", BindingFlags.NonPublic) is null &&
            typeof(SharpLinkClient).GetProperty("TypedInterceptors")?.PropertyType == typeof(SharpLinkInterceptorRegistry),
            "Client must use the shared typed registry");
        Ensure(
            !ContainsNestedType(typeof(SharpLinkClient), "ClientContinuationState"),
            "Client pipeline should not retain the legacy per-RPC continuation state");
    }

    [Test]
    public void ServerPipelineShouldUsePublishedGenerationWithoutLegacyContinuationState()
    {
        Ensure(
            typeof(SharpLinkServer).GetNestedType("ServerInterceptorGeneration", BindingFlags.NonPublic) is null &&
            typeof(SharpLinkServer).GetProperty("TypedInterceptors")?.PropertyType == typeof(SharpLinkInterceptorRegistry),
            "Server must use the shared typed registry");
        Ensure(
            !ContainsNestedType(typeof(SharpLinkServer), "ServerContinuationState"),
            "Server pipeline should not retain the legacy per-RPC continuation state");
    }

    private static bool ContainsNestedType(Type rootType, string nestedTypeName)
    {
        foreach (var nestedType in rootType.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
        {
            if (nestedType.Name == nestedTypeName || ContainsNestedType(nestedType, nestedTypeName))
                return true;
        }

        return false;
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new Exception(message);
    }
}
