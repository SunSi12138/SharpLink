namespace SharpLink.Abstractions;

// An immutable builder entry. Only the interceptor instance is stored, never a boxed payload.
internal readonly struct UnaryInterceptorStage
{
    private enum Kind : byte { Typed, LegacyUnary, Request, Response }

    private readonly object _interceptor;
    private readonly Kind _kind;

    internal UnaryInterceptorStage(ISharpLinkInterceptor interceptor) => (_interceptor, _kind) = (interceptor, Kind.Typed);
    internal UnaryInterceptorStage(ISharpLinkUnaryInterceptor interceptor) => (_interceptor, _kind) = (interceptor, Kind.LegacyUnary);
    internal UnaryInterceptorStage(ISharpLinkRequestInterceptor interceptor) => (_interceptor, _kind) = (interceptor, Kind.Request);
    internal UnaryInterceptorStage(ISharpLinkResponseInterceptor interceptor) => (_interceptor, _kind) = (interceptor, Kind.Response);

    internal bool IsResponseOnly => _kind == Kind.Response;
    internal ISharpLinkResponseInterceptor? Response => IsResponseOnly ? (ISharpLinkResponseInterceptor)_interceptor : null;

    internal ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
        TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
        => _kind switch
        {
            Kind.Typed => ((ISharpLinkInterceptor)_interceptor).InvokeAsync(request, context, next),
            Kind.LegacyUnary => ((ISharpLinkUnaryInterceptor)_interceptor).InvokeAsync(request, context, next),
            Kind.Request => next.InvokeAsync(((ISharpLinkRequestInterceptor)_interceptor).OnRequest(request, context)),
            _ => next.InvokeAsync(request)
        };
}
