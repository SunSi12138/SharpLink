namespace SharpLink.Client;

/// <summary>Optional runtime cluster-slot mutation capability of an <see cref="ISharpLinkMultiClusterClient"/>.</summary>
/// <remarks>
/// In the public extensions, the caller-facing facade owns the builder and any unbuilt resources until the operation
/// finishes, including expected rejection, failure or cancellation. Providers must not retain the builder or use it
/// after their returned operation completes. Once a provider produces a child by building it, the provider owns that
/// child: it must dispose any unpublished candidate and keep published children under coordinator ownership.
/// Caller cancellation after publication may cancel only the caller's wait, not the publication or retired-child cleanup.
/// </remarks>
public interface ISharpLinkMultiClusterMutationControl
{
    /// <summary>Applies optional coordinator defaults before the caller configures the new child's builder.</summary>
    void ConfigureChildBuilder(SharpLinkClientBuilder builder)
    {
    }

    /// <summary>Attempts to publish a child configured using the borrowed builder.</summary>
    ValueTask<SharpLinkClusterAddResult> AddClusterAsync(
        SharpLinkClusterKey cluster,
        SharpLinkClientBuilder builder,
        bool allowDynamicContracts,
        CancellationToken cancellationToken);

    /// <summary>Attempts to publish a replacement configured using the borrowed builder, then waits for bounded retirement.</summary>
    ValueTask<SharpLinkClusterReplacementResult> ReplaceClusterAsync(
        SharpLinkClusterKey cluster,
        SharpLinkClientBuilder builder,
        TimeSpan gracefulTimeout,
        CancellationToken cancellationToken);

    /// <summary>Attempts to remove a slot, then waits for bounded retirement.</summary>
    ValueTask<SharpLinkClusterRemovalResult> RemoveClusterAsync(
        SharpLinkClusterKey cluster,
        TimeSpan gracefulTimeout,
        CancellationToken cancellationToken);
}
