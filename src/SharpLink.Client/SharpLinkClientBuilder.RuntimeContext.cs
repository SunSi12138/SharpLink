namespace SharpLink.Client;

public sealed partial class SharpLinkClientBuilder
{
    /// <summary>
    /// Shares a standalone context with other endpoints. Configure runtime options on its
    /// builder. The caller owns the context and the client releases only its own reference.
    /// </summary>
    public SharpLinkClientBuilder UseRuntimeContext(SharpLinkRuntimeContext context)
    {
        Configure(() => _runtimeContextBuilder.UseSharedContext(context));
        return this;
    }

    internal void ReserveHostedRuntime(bool validateOnly)
        => Configure(() => _runtimeContextBuilder.ReserveHostedContext(validateOnly));

    internal void AttachHostedRuntime(SharpLinkRuntimeContext context)
        => Configure(() =>
        {
            _runtimeContextBuilder.AttachHostedContext(context);
        });
}
