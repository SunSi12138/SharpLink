namespace SharpLink.Server;

public sealed partial class SharpLinkServerBuilder
{
    /// <summary>
    /// Shares a caller-owned standalone context. Automatic service exposure is disabled.
    /// Enable or replace each service on this server, independently of the other endpoints.
    /// Configure runtime options on the standalone context builder.
    /// </summary>
    public SharpLinkServerBuilder UseRuntimeContext(SharpLinkRuntimeContext context)
    {
        Configure(() =>
        {
            _runtimeContextBuilder.UseSharedContext(context);
            _automaticServiceRegistration = false;
        });
        return this;
    }

    internal void ReserveHostedRuntime(bool validateOnly)
        => Configure(() => _runtimeContextBuilder.ReserveHostedContext(validateOnly));

    internal void AttachHostedRuntime(SharpLinkRuntimeContext context)
        => Configure(() =>
        {
            _runtimeContextBuilder.AttachHostedContext(context);
            _automaticServiceRegistration = false;
        });
}
