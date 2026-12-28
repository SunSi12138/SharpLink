using System.Runtime.ExceptionServices;

namespace SharpLink.Client;

/// <summary>Adds runtime mutation operations to a SharpLink multi-cluster client.</summary>
/// <remarks>
/// These operations validate arguments and observe pre-cancellation before looking up
/// <see cref="ISharpLinkMultiClusterMutationControl"/>. They report
/// <see cref="SharpLinkClusterMutationFailureCode.UnsupportedByImplementation"/> without configuring
/// a child when the runtime does not implement the capability.
/// </remarks>
public static class SharpLinkMultiClusterClientExtensions
{
    /// <summary>Builds and atomically adds a cluster slot to the local coordinator.</summary>
    /// <remarks>
    /// When the coordinator is running, a successful <see cref="SharpLinkClusterAddResult"/> means the child runtime
    /// and routes are published and coordinator-owned; it does not guarantee that the remote cluster is ready. Call
    /// <see cref="ISharpLinkMultiClusterClient.WaitForReadyAsync(SharpLinkClusterKey, CancellationToken)"/>
    /// before issuing work that requires immediate remote availability. Expected control-plane rejection is reported
    /// through <see cref="SharpLinkClusterAddResult.FailureCode"/>. Programmer errors, cancellation, configuration
    /// failures, and unexpected runtime failures remain exceptions.
    /// </remarks>
    public static ValueTask<SharpLinkClusterAddResult> AddClusterAsync(
        this ISharpLinkMultiClusterClient client,
        SharpLinkClusterKey cluster,
        Action<SharpLinkClientBuilder> configure,
        Action<SharpLinkMultiClusterSlotOptions>? configureSlot = null,
        CancellationToken cancellationToken = default)
        => AddClusterCoreAsync(
            client,
            cluster,
            configure,
            configureSlot,
            cancellationToken,
            manifestSource: null,
            routeSource: null);

    internal static ValueTask<SharpLinkClusterAddResult> AddClusterAsync(
        this ISharpLinkMultiClusterClient client,
        SharpLinkClusterKey cluster,
        Action<SharpLinkClientBuilder> configure,
        Action<SharpLinkMultiClusterSlotOptions>? configureSlot,
        CancellationToken cancellationToken,
        IGeneratedManifestSource manifestSource,
        IGeneratedClusterRouteSource routeSource)
    {
        ArgumentNullException.ThrowIfNull(manifestSource);
        ArgumentNullException.ThrowIfNull(routeSource);
        return AddClusterCoreAsync(client, cluster, configure, configureSlot, cancellationToken, manifestSource, routeSource);
    }

    private static async ValueTask<SharpLinkClusterAddResult> AddClusterCoreAsync(
        ISharpLinkMultiClusterClient client,
        SharpLinkClusterKey cluster,
        Action<SharpLinkClientBuilder> configure,
        Action<SharpLinkMultiClusterSlotOptions>? configureSlot,
        CancellationToken cancellationToken,
        IGeneratedManifestSource? manifestSource,
        IGeneratedClusterRouteSource? routeSource)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(configure);
        ValidateClusterKey(cluster);
        cancellationToken.ThrowIfCancellationRequested();
        if (client is not ISharpLinkMultiClusterMutationControl control)
            return SharpLinkClusterAddResult.Failure(SharpLinkClusterMutationFailureCode.UnsupportedByImplementation,
                UnsupportedMutationMessage);

        var builder = SharpLinkClientBuilder.Create();
        try
        {
            control.ConfigureChildBuilder(builder);
            configure(builder);
            var slotOptions = new SharpLinkMultiClusterSlotOptions();
            configureSlot?.Invoke(slotOptions);
            var operation = manifestSource is null
                ? control.AddClusterAsync(cluster, builder, slotOptions.AllowDynamicContracts, cancellationToken)
                : ((SharpLinkMultiClusterClient)client).AddClusterWithDiscoveryAsync(
                    cluster, builder, slotOptions.AllowDynamicContracts, cancellationToken, manifestSource, routeSource!);
            var result = await operation.ConfigureAwait(false);
            builder.DisposeUnbuiltResources();
            return result;
        }
        catch (Exception exception)
        {
            RethrowAfterBuilderCleanup(exception, builder);
            throw new UnreachableException();
        }
    }

    /// <summary>
    /// Builds a ready replacement, atomically switches future proxy creation, and retires the old slot.
    /// Existing proxies remain bound to the old child and reject new calls after that child stops.
    /// </summary>
    /// <remarks>
    /// Expected rejection before publication is reported through
    /// <see cref="SharpLinkClusterReplacementResult.FailureCode"/> with
    /// <see cref="SharpLinkClusterReplacementResult.Published"/> equal to <see langword="false"/>.
    /// After publication, bounded retirement is reported independently through
    /// <see cref="SharpLinkClusterReplacementResult.ReferencesReleased"/> and
    /// <see cref="SharpLinkClusterReplacementResult.ForcedStop"/>. Caller cancellation remains exceptional and
    /// never rolls back a committed publication.
    /// </remarks>
    public static async ValueTask<SharpLinkClusterReplacementResult> ReplaceClusterAsync(
        this ISharpLinkMultiClusterClient client,
        SharpLinkClusterKey cluster,
        Action<SharpLinkClientBuilder> configure,
        TimeSpan gracefulTimeout,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(configure);
        ValidateClusterKey(cluster);
        ArgumentOutOfRangeException.ThrowIfLessThan(gracefulTimeout, TimeSpan.Zero);
        cancellationToken.ThrowIfCancellationRequested();
        if (client is not ISharpLinkMultiClusterMutationControl control)
            return SharpLinkClusterReplacementResult.Failure(
                SharpLinkClusterMutationFailureCode.UnsupportedByImplementation, UnsupportedMutationMessage);

        var builder = SharpLinkClientBuilder.Create();
        try
        {
            control.ConfigureChildBuilder(builder);
            configure(builder);
            var result = await control.ReplaceClusterAsync(
                cluster,
                builder,
                gracefulTimeout,
                cancellationToken).ConfigureAwait(false);
            builder.DisposeUnbuiltResources();
            return result;
        }
        catch (Exception exception)
        {
            RethrowAfterBuilderCleanup(exception, builder);
            throw new UnreachableException();
        }
    }

    /// <summary>Atomically removes a cluster slot and starts bounded cleanup of its retired child.</summary>
    /// <remarks>
    /// Expected rejection before unpublication is reported through
    /// <see cref="SharpLinkClusterRemovalResult.FailureCode"/>. After successful unpublication, bounded cleanup is
    /// reported through <see cref="SharpLinkClusterRemovalResult.ReferencesReleased"/> and
    /// <see cref="SharpLinkClusterRemovalResult.ForcedStop"/>. Cancellation after unpublication only cancels the
    /// caller's wait; coordinator-owned cleanup continues in the background.
    /// </remarks>
    public static ValueTask<SharpLinkClusterRemovalResult> RemoveClusterAsync(
        this ISharpLinkMultiClusterClient client,
        SharpLinkClusterKey cluster,
        TimeSpan gracefulTimeout,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ValidateClusterKey(cluster);
        ArgumentOutOfRangeException.ThrowIfLessThan(gracefulTimeout, TimeSpan.Zero);
        cancellationToken.ThrowIfCancellationRequested();
        return client is ISharpLinkMultiClusterMutationControl control
            ? control.RemoveClusterAsync(cluster, gracefulTimeout, cancellationToken)
            : ValueTask.FromResult(SharpLinkClusterRemovalResult.Failure(
                SharpLinkClusterMutationFailureCode.UnsupportedByImplementation, UnsupportedMutationMessage));
    }

    private const string UnsupportedMutationMessage =
        "This ISharpLinkMultiClusterClient implementation does not support runtime cluster slot mutations.";

    private static void ValidateClusterKey(SharpLinkClusterKey cluster)
    {
        if (!SharpLinkClusterKey.IsValid(cluster.Value))
            throw new ArgumentException("A valid non-default SharpLinkClusterKey is required.", nameof(cluster));
    }

    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    private static void RethrowAfterBuilderCleanup(Exception exception, SharpLinkClientBuilder builder)
    {
        try
        {
            builder.DisposeUnbuiltResources();
        }
        catch (Exception cleanupException)
        {
            throw new AggregateException(exception, cleanupException);
        }

        ExceptionDispatchInfo.Capture(exception).Throw();
        throw new UnreachableException();
    }
}
