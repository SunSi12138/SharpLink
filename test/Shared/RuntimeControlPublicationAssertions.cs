global using SharpLink.Testing;

namespace SharpLink.Testing;

internal static class RuntimeControlPublicationAssertions
{
    internal static void RequirePublished(this SharpLinkRuntimeConfigurationUpdateResult result)
    {
        if (!result.Succeeded)
            throw new System.Exception($"Expected control-plane publication but received {result.FailureCode}: {result.Message}");
    }

    internal static Abstractions.SharpLinkServerDesiredSessionSnapshot RequirePublished(
        this SharpLinkServerDesiredSessionPublicationResult result)
    {
        if (!result.Succeeded || result.FailureCode != SharpLinkRuntimeConfigurationUpdateFailureCode.None ||
            result.Snapshot is not { } snapshot)
            throw new System.Exception($"Expected a published session snapshot but received {result.FailureCode}: {result.Message}");
        return snapshot;
    }
}
