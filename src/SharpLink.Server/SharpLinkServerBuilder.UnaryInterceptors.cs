namespace SharpLink.Server;

public sealed partial class SharpLinkServerBuilder
{
    private readonly List<UnaryInterceptorStage> _unaryInterceptors = [];

    /// <summary>Adds an around interceptor to generated calls on the built Server.</summary>
    public SharpLinkServerBuilder AddInterceptor(ISharpLinkInterceptor interceptor)
    {
        ArgumentNullException.ThrowIfNull(interceptor);
        Configure(() => _unaryInterceptors.Add(new(interceptor)));
        return this;
    }

    /// <summary>Adds a global or exact-type typed interceptor in registration order.</summary>
    public SharpLinkServerBuilder AddInterceptor(SharpLinkInterceptorRegistration registration)
    {
        ArgumentNullException.ThrowIfNull(registration);
        Configure(() => _unaryInterceptors.Add(registration.Stage));
        return this;
    }
}
