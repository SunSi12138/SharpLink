global using SharpLink.Testing;

namespace SharpLink.Testing;

internal static class RuntimeControlPublicationAssertions
{
    internal static void RequirePublished(this SharpLinkRuntimeConfigurationUpdateResult result)
    {
        if (!result.Succeeded)
            throw new System.Exception($"Expected control-plane publication but received {result.FailureCode}: {result.Message}");
    }
}
