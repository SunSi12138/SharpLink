namespace SharpLink.Runtime;

public sealed partial class SharpLinkRuntimeContext
{
    // Only a standalone context has an owner independent of an endpoint's lifetime.
    // The same lock linearizes acquisition, owner closure and the final return. No
    // application callback or resource disposal runs under that lock.
    private SharedOwnership? _sharing;
    internal bool IsShared => _sharing is not null;

    private sealed class SharedOwnership(SharpLinkRuntimeContextBuildPlan plan)
    {
        internal SharpLinkRuntimeContextBuildPlan? Plan = plan;
        internal int Endpoints;
        internal readonly Dictionary<System.Reflection.Assembly, SharedManifest> Dynamic =
            new(ReferenceEqualityComparer.Instance);
    }

    internal void EnableSharing(SharpLinkRuntimeContextBuildPlan plan)
        => _sharing = new(plan.ForSharing(this));

    internal SharpLinkRuntimeContextBuildPlan GetSharedPlan()
    {
        lock (_registrationGate)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            var owner = _sharing ?? throw new InvalidOperationException(
                "UseRuntimeContext requires an independently owned context built by SharpLinkRuntimeContextBuilder.");
            return owner.Plan ?? throw new ObjectDisposedException(nameof(SharpLinkRuntimeContext));
        }
    }

    internal SharpLinkRuntimeContext AcquireEndpoint()
    {
        lock (_registrationGate)
        {
            ObjectDisposedException.ThrowIf(_sharing?.Plan is null, this);
            checked { _sharing!.Endpoints++; }
            return this;
        }
    }

    // Called exactly once, by rollback or the endpoint's final cleanup after draining.
    internal void ReleaseEndpoint()
    {
        if (_sharing is { } owner)
        {
            lock (_registrationGate)
            {
                if (owner.Endpoints == 0)
                    throw new InvalidOperationException("The shared context has no outstanding endpoint references.");
                if (--owner.Endpoints != 0 || owner.Plan is not null)
                    return;
            }
        }
        DisposeResources();
    }

    /// <summary>
    /// Closes this context to new endpoints. Active endpoints retain their codecs, adapter
    /// scopes and buffers until the last endpoint finishes cleanup. The clock remains caller-owned.
    /// </summary>
    public void Dispose()
    {
        if (_sharing is { } owner)
        {
            lock (_registrationGate)
            {
                if (owner.Plan is null)
                    return;
                owner.Plan = null;
                if (owner.Endpoints != 0)
                    return;
            }
        }
        DisposeResources();
    }
}

public sealed partial class SharpLinkRuntimeContextBuilder
{
    private SharpLinkRuntimeContext? _sharedContext;
    private bool _privateRuntimeConfigured;
    private bool _hosted;

    internal void ReserveHostedContext(bool validateOnly)
    {
        if (_sharedContext is not null || _privateRuntimeConfigured)
            throw SharedConfigurationConflict();
        if (!validateOnly)
            _hosted = true;
    }

    internal void AttachHostedContext(SharpLinkRuntimeContext context)
    {
        if (!_hosted || _sharedContext is not null)
            throw SharedConfigurationConflict();
        _sharedContext = context;
    }

    internal void UseSharedContext(SharpLinkRuntimeContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (_hosted || _sharedContext is not null || _privateRuntimeConfigured)
            throw SharedConfigurationConflict();
        _ = context.GetSharedPlan();
        _sharedContext = context;
    }

    private void ConfigurePrivateRuntime()
    {
        if (_hosted || _sharedContext is not null)
            throw SharedConfigurationConflict();
        _privateRuntimeConfigured = true;
    }

    private static InvalidOperationException SharedConfigurationConflict()
        => new("AddSharpLink and UseRuntimeContext cannot be repeated or combined with endpoint runtime configuration. " +
            "Configure runtime, protocol, pool, state stores, manifests and clock on SharpLinkRuntimeContextBuilder.");
}
