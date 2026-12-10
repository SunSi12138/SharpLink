namespace SharpLink.Server;

public sealed partial class SharpLinkServerBuilder
{
    private readonly List<UnaryInterceptorStage> _unaryInterceptors = [];

    /// <summary>Adds a typed interceptor to all generated Unary calls on the built Server.</summary>
    public SharpLinkServerBuilder AddUnaryInterceptor(ISharpLinkUnaryInterceptor interceptor)
    {
        ArgumentNullException.ThrowIfNull(interceptor);
        Configure(() => _unaryInterceptors.Add(new(interceptor)));
        return this;
    }

    /// <summary>Adds a typed around interceptor to all generated Unary calls on the built Server.</summary>
    public SharpLinkServerBuilder AddTypedInterceptor(ISharpLinkInterceptor interceptor)
    {
        ArgumentNullException.ThrowIfNull(interceptor);
        Configure(() => _unaryInterceptors.Add(new(interceptor)));
        return this;
    }

    /// <summary>Adds a global or exact-type typed interceptor in registration order.</summary>
    public SharpLinkServerBuilder AddTypedInterceptorRegistration(SharpLinkInterceptorRegistration registration)
    {
        ArgumentNullException.ThrowIfNull(registration);
        Configure(() => _unaryInterceptors.Add(registration.Stage));
        return this;
    }

    /// <summary>Adds a request transform to all generated Unary calls on the built Server.</summary>
    public SharpLinkServerBuilder AddRequestInterceptor(ISharpLinkRequestInterceptor interceptor)
    {
        ArgumentNullException.ThrowIfNull(interceptor);
        Configure(() => _unaryInterceptors.Add(new(interceptor)));
        return this;
    }

    /// <summary>Adds a response transform to generated Unary calls with a successful payload on the built Server.</summary>
    public SharpLinkServerBuilder AddResponseInterceptor(ISharpLinkResponseInterceptor interceptor)
    {
        ArgumentNullException.ThrowIfNull(interceptor);
        Configure(() => _unaryInterceptors.Add(new(interceptor)));
        return this;
    }
}
