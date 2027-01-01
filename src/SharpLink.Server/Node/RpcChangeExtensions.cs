using System.Reflection;

namespace SharpLink;

/// <summary>Conditional writes that check the publisher epoch, owner and revision.
/// Prefer <c>expectedChange</c> when forwarding a revision between nodes or retaining it
/// across registrations. The numeric instance methods assume the receiver's own scope.</summary>
public static class RpcChangeExtensions
{
    /// <summary>Withdraws the matching registration.</summary>
    public static ValueTask<ChangeReceipt> RemoveServiceAsync(this RpcRegistration service,
        RpcChangeRevision expectedChange, CancellationToken cancellationToken = default)
        => service.RemoveServiceAsync(expectedChange.Require(service.RevisionStamp, cancellationToken), cancellationToken);

    /// <summary>Attempts to withdraw the matching registration.</summary>
    public static ValueTask<ChangeResult<ChangeReceipt>> TryRemoveServiceAsync(this RpcRegistration service,
        RpcChangeRevision expectedChange, CancellationToken cancellationToken = default)
        => ChangeResult<ChangeReceipt>.TryAsync(() => service.RemoveServiceAsync(expectedChange, cancellationToken));

    // Service changes check cancellation before inspecting their arguments.
    // Preserve that order without loading a manifest for a rejected condition.
    private static long RequireServiceChange(RpcRegistration service, RpcChangeRevision expectedChange,
        object value, string paramName, CancellationToken token, RpcLifetime? lifetime = null)
    {
        token.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(value, paramName);
        if (lifetime.HasValue) ServiceGeneration.ValidateLifetime(lifetime.Value);
        return expectedChange.Require(service.RevisionStamp, token);
    }

    /// <summary>Replaces a service instance at the specified revision.</summary>
    public static ValueTask<ChangeReceipt> ReplaceServiceAsync<T>(this RpcService<T> service, T instance,
        RpcChangeRevision expectedChange, CancellationToken cancellationToken = default) where T : class, IService
        => service.ReplaceServiceAsync(instance,
            RequireServiceChange(service, expectedChange, instance, nameof(instance), cancellationToken), cancellationToken);

    /// <summary>Attempts to replace a service instance at the specified revision.</summary>
    public static ValueTask<ChangeResult<ChangeReceipt>> TryReplaceServiceAsync<T>(this RpcService<T> service, T instance,
        RpcChangeRevision expectedChange, CancellationToken cancellationToken = default) where T : class, IService
        => ChangeResult<ChangeReceipt>.TryAsync(() =>
            service.ReplaceServiceAsync(instance, expectedChange, cancellationToken));

    /// <summary>Replaces a factory-backed service at the specified revision.</summary>
    public static ValueTask<ChangeReceipt> ReplaceServiceAsync<T>(this RpcService<T> service,
        Func<IServiceProvider, T> factory, RpcLifetime lifetime,
        RpcChangeRevision expectedChange, CancellationToken cancellationToken = default) where T : class, IService
        => service.ReplaceServiceAsync(factory, lifetime,
            RequireServiceChange(service, expectedChange, factory, nameof(factory), cancellationToken, lifetime),
            cancellationToken);

    /// <summary>Attempts to replace a factory-backed service at the specified revision.</summary>
    public static ValueTask<ChangeResult<ChangeReceipt>> TryReplaceServiceAsync<T>(this RpcService<T> service,
        Func<IServiceProvider, T> factory, RpcLifetime lifetime,
        RpcChangeRevision expectedChange, CancellationToken cancellationToken = default) where T : class, IService
        => ChangeResult<ChangeReceipt>.TryAsync(() =>
            service.ReplaceServiceAsync(factory, lifetime, expectedChange, cancellationToken));

    /// <summary>Replaces a service group at the specified revision.</summary>
    public static ValueTask<ChangeReceipt> ReplaceServiceAsync(this RpcServiceGroup group, Assembly assembly,
        RpcChangeRevision expectedChange, CancellationToken cancellationToken = default)
        => group.ReplaceServiceAsync(assembly,
            RequireServiceChange(group, expectedChange, assembly, nameof(assembly), cancellationToken), cancellationToken);

    /// <summary>Attempts to replace a service group at the specified revision.</summary>
    public static ValueTask<ChangeResult<ChangeReceipt>> TryReplaceServiceAsync(this RpcServiceGroup group,
        Assembly assembly,
        RpcChangeRevision expectedChange, CancellationToken cancellationToken = default)
        => ChangeResult<ChangeReceipt>.TryAsync(() =>
            group.ReplaceServiceAsync(assembly, expectedChange, cancellationToken));

    /// <summary>Replaces one service at the specified group revision.</summary>
    public static ValueTask<ChangeReceipt> ReplaceServiceAsync<T>(this RpcServiceGroup group, T instance,
        RpcChangeRevision expectedChange, CancellationToken cancellationToken = default) where T : class, IService
        => group.ReplaceServiceAsync(instance,
            RequireServiceChange(group, expectedChange, instance, nameof(instance), cancellationToken), cancellationToken);

    /// <summary>Attempts to replace one service at the specified group revision.</summary>
    public static ValueTask<ChangeResult<ChangeReceipt>> TryReplaceServiceAsync<T>(this RpcServiceGroup group, T instance,
        RpcChangeRevision expectedChange, CancellationToken cancellationToken = default) where T : class, IService
        => ChangeResult<ChangeReceipt>.TryAsync(() =>
            group.ReplaceServiceAsync(instance, expectedChange, cancellationToken));

    /// <summary>Stages a service instance at the specified revision.</summary>
    public static ValueTask<RpcRollout> StageServiceAsync<T>(this RpcService<T> service, T instance,
        RpcChangeRevision expectedChange, CancellationToken cancellationToken = default) where T : class, IService
        => service.StageServiceAsync(instance,
            RequireServiceChange(service, expectedChange, instance, nameof(instance), cancellationToken), cancellationToken);

    /// <summary>Attempts to stage a service instance at the specified revision.</summary>
    public static ValueTask<ChangeResult<RpcRollout>> TryStageServiceAsync<T>(this RpcService<T> service, T instance,
        RpcChangeRevision expectedChange, CancellationToken cancellationToken = default) where T : class, IService
        => ChangeResult<RpcRollout>.TryAsync(() => service.StageServiceAsync(instance, expectedChange, cancellationToken));

    /// <summary>Stages a factory-backed service at the specified revision.</summary>
    public static ValueTask<RpcRollout> StageServiceAsync<T>(this RpcService<T> service,
        Func<IServiceProvider, T> factory, RpcLifetime lifetime,
        RpcChangeRevision expectedChange, CancellationToken cancellationToken = default) where T : class, IService
        => service.StageServiceAsync(factory, lifetime,
            RequireServiceChange(service, expectedChange, factory, nameof(factory), cancellationToken, lifetime),
            cancellationToken);

    /// <summary>Attempts to stage a factory-backed service at the specified revision.</summary>
    public static ValueTask<ChangeResult<RpcRollout>> TryStageServiceAsync<T>(this RpcService<T> service,
        Func<IServiceProvider, T> factory, RpcLifetime lifetime,
        RpcChangeRevision expectedChange, CancellationToken cancellationToken = default) where T : class, IService
        => ChangeResult<RpcRollout>.TryAsync(() =>
            service.StageServiceAsync(factory, lifetime, expectedChange, cancellationToken));

    /// <summary>Stages a service group at the specified revision.</summary>
    public static ValueTask<RpcRollout> StageServiceAsync(this RpcServiceGroup group, Assembly assembly,
        RpcChangeRevision expectedChange, CancellationToken cancellationToken = default)
        => group.StageServiceAsync(assembly,
            RequireServiceChange(group, expectedChange, assembly, nameof(assembly), cancellationToken), cancellationToken);

    /// <summary>Attempts to stage a service group at the specified revision.</summary>
    public static ValueTask<ChangeResult<RpcRollout>> TryStageServiceAsync(this RpcServiceGroup group, Assembly assembly,
        RpcChangeRevision expectedChange, CancellationToken cancellationToken = default)
        => ChangeResult<RpcRollout>.TryAsync(() => group.StageServiceAsync(assembly, expectedChange, cancellationToken));

    /// <summary>Sets the candidate weight at the specified revision.</summary>
    public static ValueTask<ChangeReceipt> SetWeightAsync(this RpcRollout rollout, int percent,
        RpcChangeRevision expectedChange, CancellationToken cancellationToken = default)
    {
        RpcRollout.ValidateWeight(percent);
        return rollout.SetWeightAsync(percent,
            expectedChange.Require(rollout.RevisionStamp, cancellationToken), cancellationToken);
    }

    /// <summary>Attempts to set the candidate weight at the specified revision.</summary>
    public static ValueTask<ChangeResult<ChangeReceipt>> TrySetWeightAsync(this RpcRollout rollout, int percent,
        RpcChangeRevision expectedChange, CancellationToken cancellationToken = default)
        => ChangeResult<ChangeReceipt>.TryAsync(() => rollout.SetWeightAsync(percent, expectedChange, cancellationToken));

    /// <summary>Updates the candidate health policy at the specified revision.</summary>
    public static ValueTask<ChangeReceipt> UpdateHealthAsync(this RpcRollout rollout, RpcRolloutHealthPolicy? policy,
        RpcChangeRevision expectedChange, CancellationToken cancellationToken = default)
    {
        RpcRollout.ValidateHealthPolicy(policy);
        return rollout.UpdateHealthAsync(policy,
            expectedChange.Require(rollout.RevisionStamp, cancellationToken), cancellationToken);
    }

    /// <summary>Attempts to update the candidate health policy at the specified revision.</summary>
    public static ValueTask<ChangeResult<ChangeReceipt>> TryUpdateHealthAsync(this RpcRollout rollout,
        RpcRolloutHealthPolicy? policy,
        RpcChangeRevision expectedChange, CancellationToken cancellationToken = default)
        => ChangeResult<ChangeReceipt>.TryAsync(() =>
            rollout.UpdateHealthAsync(policy, expectedChange, cancellationToken));

    /// <summary>Promotes the matching candidate.</summary>
    public static ValueTask<ChangeReceipt> PromoteAsync(this RpcRollout rollout,
        RpcChangeRevision expectedChange, CancellationToken cancellationToken = default)
        => rollout.PromoteAsync(expectedChange.Require(rollout.RevisionStamp, cancellationToken), cancellationToken);

    /// <summary>Attempts to promote the matching candidate.</summary>
    public static ValueTask<ChangeResult<ChangeReceipt>> TryPromoteAsync(this RpcRollout rollout,
        RpcChangeRevision expectedChange, CancellationToken cancellationToken = default)
        => ChangeResult<ChangeReceipt>.TryAsync(() => rollout.PromoteAsync(expectedChange, cancellationToken));

    /// <summary>Discards the matching candidate.</summary>
    public static ValueTask<ChangeReceipt> DiscardAsync(this RpcRollout rollout,
        RpcChangeRevision expectedChange, CancellationToken cancellationToken = default)
        => rollout.DiscardAsync(expectedChange.Require(rollout.RevisionStamp, cancellationToken), cancellationToken);

    /// <summary>Attempts to discard the matching candidate.</summary>
    public static ValueTask<ChangeResult<ChangeReceipt>> TryDiscardAsync(this RpcRollout rollout,
        RpcChangeRevision expectedChange, CancellationToken cancellationToken = default)
        => ChangeResult<ChangeReceipt>.TryAsync(() => rollout.DiscardAsync(expectedChange, cancellationToken));

    /// <summary>Updates the matching admission policy.</summary>
    public static ValueTask<ChangeReceipt> UpdateAdmissionAsync(this SharpLinkNode node, NodeAdmissionPolicy policy,
        RpcChangeRevision expectedChange, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(policy);
        policy.Validate();
        return node.UpdateAdmissionAsync(policy,
            expectedChange.Require(node.AdmissionRevisionStamp, cancellationToken), cancellationToken);
    }

    /// <summary>Attempts to update the matching admission policy.</summary>
    public static ValueTask<ChangeResult<ChangeReceipt>> TryUpdateAdmissionAsync(this SharpLinkNode node,
        NodeAdmissionPolicy policy,
        RpcChangeRevision expectedChange, CancellationToken cancellationToken = default)
        => ChangeResult<ChangeReceipt>.TryAsync(() =>
            node.UpdateAdmissionAsync(policy, expectedChange, cancellationToken));

    /// <summary>Replaces one direction of the matching interceptor catalog.</summary>
    public static ValueTask<ChangeReceipt> ReplaceInterceptorsAsync(this SharpLinkNode node,
        IEnumerable<SharpLinkInterceptorRegistration> registrations,
        RpcChangeRevision expectedChange, bool outbound = false, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(registrations);
        return node.ReplaceInterceptorsAsync(registrations, outbound,
            expectedChange.Require(node.InterceptorRevisionStamp, cancellationToken), cancellationToken);
    }

    /// <summary>Attempts to replace one direction of the matching interceptor catalog.</summary>
    public static ValueTask<ChangeResult<ChangeReceipt>> TryReplaceInterceptorsAsync(this SharpLinkNode node,
        IEnumerable<SharpLinkInterceptorRegistration> registrations,
        RpcChangeRevision expectedChange, bool outbound = false, CancellationToken cancellationToken = default)
        => ChangeResult<ChangeReceipt>.TryAsync(() =>
            node.ReplaceInterceptorsAsync(registrations, expectedChange, outbound, cancellationToken));

    /// <summary>Updates one direction of the matching compression policy.</summary>
    public static ValueTask<ChangeReceipt> UpdateCompressionAsync(this SharpLinkNode node,
        SharpLinkCompressionSendPolicy policy,
        RpcChangeRevision expectedChange, bool responses = false, CancellationToken cancellationToken = default)
    {
        CompressionSendPolicySnapshot.Validate(policy);
        return node.UpdateCompressionAsync(policy, responses,
            expectedChange.Require(node.CompressionRevisionStamp, cancellationToken), cancellationToken);
    }

    /// <summary>Attempts to update one direction of the matching compression policy.</summary>
    public static ValueTask<ChangeResult<ChangeReceipt>> TryUpdateCompressionAsync(this SharpLinkNode node,
        SharpLinkCompressionSendPolicy policy,
        RpcChangeRevision expectedChange, bool responses = false, CancellationToken cancellationToken = default)
        => ChangeResult<ChangeReceipt>.TryAsync(() =>
            node.UpdateCompressionAsync(policy, expectedChange, responses, cancellationToken));

    /// <summary>Replaces the matching target snapshot.</summary>
    public static ValueTask<ChangeReceipt> ReplaceAsync(this RpcTarget target, NodeTargetOptions options, TimeSpan timeout,
        RpcChangeRevision expectedChange, CancellationToken cancellationToken = default)
    {
        RpcTarget.ValidateChangeTimeout(timeout);
        return target.ReplaceAsync(options, timeout,
            expectedChange.Require(target.RevisionStamp, cancellationToken), cancellationToken);
    }

    /// <summary>Attempts to replace the matching target snapshot.</summary>
    public static ValueTask<ChangeResult<ChangeReceipt>> TryReplaceAsync(this RpcTarget target,
        NodeTargetOptions options, TimeSpan timeout,
        RpcChangeRevision expectedChange, CancellationToken cancellationToken = default)
        => target.TryChangeAtAsync(options, null, timeout, expectedChange, cancellationToken);

    /// <summary>Withdraws the matching target.</summary>
    public static ValueTask<ChangeReceipt> RemoveAsync(this RpcTarget target,
        RpcChangeRevision expectedChange, CancellationToken cancellationToken = default)
        => target.RemoveAsync(expectedChange.Require(target.RevisionStamp, cancellationToken), cancellationToken);

    /// <summary>Attempts to withdraw the matching target.</summary>
    public static ValueTask<ChangeResult<ChangeReceipt>> TryRemoveAsync(this RpcTarget target,
        RpcChangeRevision expectedChange, CancellationToken cancellationToken = default)
        => ChangeResult<ChangeReceipt>.TryAsync(() => target.RemoveAsync(expectedChange, cancellationToken));

    /// <summary>Refreshes the matching target. A stale resolver result returns null.</summary>
    public static ValueTask<ChangeReceipt?> RefreshAsync(this RpcTarget target,
        Func<CancellationToken, ValueTask<NodeTargetResolution>> resolver, TimeSpan timeout,
        RpcChangeRevision expectedChange, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(resolver);
        RpcTarget.ValidateChangeTimeout(timeout);
        return target.RefreshAtAsync(resolver, timeout,
            expectedChange.Require(target.RevisionStamp, cancellationToken), cancellationToken);
    }

    /// <summary>Attempts to refresh the matching target. A stale resolver result reports Conflict.
    /// Resolver exceptions and caller cancellation propagate.</summary>
    public static ValueTask<ChangeResult<ChangeReceipt>> TryRefreshAsync(this RpcTarget target,
        Func<CancellationToken, ValueTask<NodeTargetResolution>> resolver, TimeSpan timeout,
        RpcChangeRevision expectedChange, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(resolver);
        return target.TryChangeAtAsync(null, resolver, timeout, expectedChange, cancellationToken);
    }
}
