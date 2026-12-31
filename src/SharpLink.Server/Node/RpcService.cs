using System.Reflection;

namespace SharpLink;

/// <summary>Holds update and removal rights over a service publication.</summary>
public abstract class RpcRegistration : IAsyncDisposable
{
    internal readonly SharpLinkNode Node;
    internal readonly Expose Exposure;
    internal Dictionary<long, ServiceGeneration> Primary = [];
    internal Dictionary<long, ServiceGeneration>? Staged;
    internal RpcRollout? Rollout;
    internal int Weight;
    internal ChangeReceipt? Removed;
    internal long Version;

    internal RpcRegistration(SharpLinkNode node, Expose expose) => (Node, Exposure) = (node, expose);

    /// <summary>Gets the stable owner identity.</summary>
    public Guid RegistrationId { get; } = Guid.NewGuid();
    /// <summary>Gets the latest committed revision observed by this handle.</summary>
    public long Revision => Volatile.Read(ref Version);
    /// <summary>Gets the most recent publication receipt.</summary>
    public ChangeReceipt LastChange { get; internal set; } = null!;

    /// <summary>Revokes admission for all services in this registration and returns a drain receipt.</summary>
    public ValueTask<ChangeReceipt> RemoveServiceAsync(long? expectedRevision = null, CancellationToken cancellationToken = default)
        => new(Node.Remove(this, expectedRevision ?? Revision, cancellationToken));

    /// <summary>Attempts withdrawal using the supplied or current revision.</summary>
    public ValueTask<ChangeResult<ChangeReceipt>> TryRemoveServiceAsync(long? expectedRevision = null, CancellationToken cancellationToken = default)
        => ChangeResult<ChangeReceipt>.TryAsync(() => RemoveServiceAsync(expectedRevision, cancellationToken));

    /// <summary>Releases this owner and waits for outstanding cleanup.</summary>
    public async ValueTask DisposeAsync()
        => await Node.Remove(this, null, default).Retirement.WhenReleased.ConfigureAwait(false);
}

/// <summary>Owns a single generated contract.</summary>
public sealed class RpcService<T> : RpcRegistration where T : class, IService
{
    internal RpcService(SharpLinkNode node, Expose expose) : base(node, expose) { }

    /// <summary>Publishes a replacement and returns a receipt for displaced resources.</summary>
    public ValueTask<ChangeReceipt> ReplaceServiceAsync(T instance, long? expectedRevision = null, CancellationToken cancellationToken = default)
        => new(Node.Change(this, expectedRevision ?? Revision, () => Node.Single(instance), cancellationToken));

    /// <summary>Publishes a replacement and returns a receipt for displaced resources.</summary>
    public ValueTask<ChangeReceipt> ReplaceServiceAsync(Func<IServiceProvider, T> factory, RpcLifetime lifetime,
        long? expectedRevision = null, CancellationToken cancellationToken = default)
        => new(Node.Change(this, expectedRevision ?? Revision, () => Node.Single(factory, lifetime), cancellationToken));

    /// <summary>Attempts replacement without throwing on revision conflicts.</summary>
    public ValueTask<ChangeResult<ChangeReceipt>> TryReplaceServiceAsync(T instance, long? expectedRevision = null, CancellationToken cancellationToken = default)
        => ChangeResult<ChangeReceipt>.TryAsync(() => ReplaceServiceAsync(instance, expectedRevision, cancellationToken));

    /// <summary>Attempts replacement without throwing on revision conflicts.</summary>
    public ValueTask<ChangeResult<ChangeReceipt>> TryReplaceServiceAsync(Func<IServiceProvider, T> factory, RpcLifetime lifetime,
        long? expectedRevision = null, CancellationToken cancellationToken = default)
        => ChangeResult<ChangeReceipt>.TryAsync(() => ReplaceServiceAsync(factory, lifetime, expectedRevision, cancellationToken));

    /// <summary>Stages a compatible generation with zero initial traffic.</summary>
    public ValueTask<RpcRollout> StageServiceAsync(T instance, long? expectedRevision = null, CancellationToken cancellationToken = default)
        => new(Node.Stage(this, expectedRevision ?? Revision, () => Node.Single(instance), cancellationToken));

    internal IReadOnlyList<SharpLinkGeneratedMethodDescriptor> DiscoverGateway(string endpoint, SharpLinkAuthenticationContext? auth,
        out long revision) => Node.DiscoverGateway(this, endpoint, auth, out revision);

    internal bool CanDiscoverGateway(string endpoint, SharpLinkAuthenticationContext? auth)
        => Node.CanDiscoverGateway(this, endpoint, auth);

    internal async ValueTask<RpcServiceCall<T>> AcquireGatewayAsync(string endpoint, long methodId,
        SharpLinkCallContextSnapshot context, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var lease = await Node.AcquireAsync<T>(this, endpoint, context.Authentication, context.SessionId, 0, methodId, null, token).ConfigureAwait(false);
        try
        {
            await lease.ActivateAsync(context.SessionId).ConfigureAwait(false);
            return lease;
        }
        catch { await lease.DisposeAsync().ConfigureAwait(false); throw; }
    }

    internal ValueTask CloseGatewaySessionAsync(string sessionId) => Node.CloseSessionAsync(sessionId, deferBusy: true);
}

/// <summary>Owns all services published by a single assembly transaction.</summary>
public sealed class RpcServiceGroup : RpcRegistration
{
    internal RpcServiceGroup(SharpLinkNode node, Expose expose) : base(node, expose) { }

    /// <summary>Publishes a replacement and returns a receipt for displaced resources.</summary>
    public ValueTask<ChangeReceipt> ReplaceServiceAsync(Assembly assembly, long? expectedRevision = null, CancellationToken cancellationToken = default)
        => new(Node.Change(this, expectedRevision ?? Revision, () => Node.Group(assembly), cancellationToken));

    /// <summary>Publishes a replacement and returns a receipt for displaced resources.</summary>
    public ValueTask<ChangeReceipt> ReplaceServiceAsync<T>(T instance, long? expectedRevision = null, CancellationToken cancellationToken = default)
        where T : class, IService
        => new(Node.Change(this, expectedRevision ?? Revision, () => Node.Override(this, instance), cancellationToken, partial: true));

    /// <summary>Attempts replacement without throwing on revision conflicts.</summary>
    public ValueTask<ChangeResult<ChangeReceipt>> TryReplaceServiceAsync(Assembly assembly, long? expectedRevision = null, CancellationToken cancellationToken = default)
        => ChangeResult<ChangeReceipt>.TryAsync(() => ReplaceServiceAsync(assembly, expectedRevision, cancellationToken));

    /// <summary>Attempts replacement without throwing on revision conflicts.</summary>
    public ValueTask<ChangeResult<ChangeReceipt>> TryReplaceServiceAsync<T>(T instance, long? expectedRevision = null, CancellationToken cancellationToken = default)
        where T : class, IService
        => ChangeResult<ChangeReceipt>.TryAsync(() => ReplaceServiceAsync(instance, expectedRevision, cancellationToken));

    /// <summary>Stages a compatible generation with zero initial traffic.</summary>
    public ValueTask<RpcRollout> StageServiceAsync(Assembly assembly, long? expectedRevision = null, CancellationToken cancellationToken = default)
        => new(Node.Stage(this, expectedRevision ?? Revision, () => Node.Group(assembly), cancellationToken));
}

/// <summary>Controls a staged generation until promotion or discard.</summary>
public sealed partial class RpcRollout
{
    internal readonly RpcRegistration Owner;
    internal long Version;
    internal RpcRollout(RpcRegistration owner) => Owner = owner;
    /// <summary>Gets the latest committed revision observed by this handle.</summary>
    public long Revision => Volatile.Read(ref Version);
    /// <summary>Gets the stable owner identity.</summary>
    public Guid RegistrationId => Owner.RegistrationId;

    /// <summary>Sets the percentage of future bindings assigned to the staged generation.</summary>
    public ValueTask<ChangeReceipt> SetWeightAsync(int percent, long? expectedRevision = null, CancellationToken cancellationToken = default)
    {
        if (percent is < 0 or > 100) throw new ArgumentOutOfRangeException(nameof(percent));
        return new(Owner.Node.UpdateRollout(this, expectedRevision ?? Revision, percent, false, cancellationToken));
    }
    /// <summary>Makes the staged generation primary and retires the old one.</summary>
    public ValueTask<ChangeReceipt> PromoteAsync(long? expectedRevision = null, CancellationToken cancellationToken = default)
        => new(Owner.Node.UpdateRollout(this, expectedRevision ?? Revision, null, true, cancellationToken));
    /// <summary>Retires the staged generation and keeps the primary.</summary>
    public ValueTask<ChangeReceipt> DiscardAsync(long? expectedRevision = null, CancellationToken cancellationToken = default)
        => new(Owner.Node.UpdateRollout(this, expectedRevision ?? Revision, null, false, cancellationToken));
}
