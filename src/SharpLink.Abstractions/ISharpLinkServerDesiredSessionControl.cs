namespace SharpLink.Abstractions.Capabilities;

/// <summary>Optional publication and inspection of desired configuration for future accepted sessions.</summary>
public interface ISharpLinkServerDesiredSessionControl
{
    /// <summary>Gets the currently published desired configuration.</summary>
    SharpLinkServerDesiredSessionSnapshot DesiredSession { get; }

    /// <summary>Attempts to publish a fully validated desired configuration and, optionally, request rolling refresh.</summary>
    /// <remarks>
    /// Invalid input, cancellation and unexpected failures remain exceptions. An already-cancelled caller
    /// token is rejected before publication. After a server-owned rolling refresh starts, caller cancellation
    /// only stops this caller's wait.
    /// </remarks>
    ValueTask<SharpLinkServerDesiredSessionPublicationResult> TryPublishDesiredSessionAsync(
        SharpLinkServerDesiredSessionConfiguration configuration,
        SharpLinkSessionRolloutMode rolloutMode = SharpLinkSessionRolloutMode.FutureOnly,
        CancellationToken cancellationToken = default);
}
