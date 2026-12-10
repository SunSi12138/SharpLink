namespace SharpLink.Abstractions;

// An immutable builder entry. Only the interceptor instance is stored, never a boxed payload.
internal readonly struct UnaryInterceptorStage
{
    private enum Kind : byte { Typed, LegacyUnary, Request, Response, Closed }

    private readonly object _interceptor;
    private readonly Kind _kind;
    internal MessageDirection Messages { get; }

    internal enum MessageDirection : byte { None, Request, Response }

    internal UnaryInterceptorStage(ISharpLinkInterceptor interceptor) => (_interceptor, _kind) = (interceptor, Kind.Typed);
    internal UnaryInterceptorStage(ISharpLinkUnaryInterceptor interceptor) => (_interceptor, _kind) = (interceptor, Kind.LegacyUnary);
    internal UnaryInterceptorStage(ISharpLinkRequestInterceptor interceptor, MessageDirection messages = default)
        => (_interceptor, _kind, Messages) = (interceptor, Kind.Request, messages);
    internal UnaryInterceptorStage(ISharpLinkResponseInterceptor interceptor, MessageDirection messages = default)
        => (_interceptor, _kind, Messages) = (interceptor, Kind.Response, messages);
    internal UnaryInterceptorStage(ClosedUnaryInterceptorStage interceptor, MessageDirection messages = default)
        => (_interceptor, _kind, Messages) = (interceptor, Kind.Closed, messages);

    internal bool IsLegacyUnary => _kind == Kind.LegacyUnary;
    internal bool IsClosed => _kind == Kind.Closed;
    internal bool IsResponseOnly => _kind == Kind.Response ||
        (_kind == Kind.Closed && ((ClosedUnaryInterceptorStage)_interceptor).IsResponseOnly);

    internal bool Matches(Type request, Type? response)
        => _kind != Kind.Closed || ((ClosedUnaryInterceptorStage)_interceptor).Matches(request, response);

    internal TRequest TransformRequest<TRequest>(TRequest request, SharpLinkUnaryCallContext context)
        => _kind == Kind.Request ? ((ISharpLinkRequestInterceptor)_interceptor).OnRequest(request, context)
            : ((ClosedUnaryInterceptorStage)_interceptor).TransformRequest(request, context);

    internal TResponse Transform<TResponse>(TResponse result, SharpLinkUnaryCallContext context)
        => _kind == Kind.Response ? ((ISharpLinkResponseInterceptor)_interceptor).OnResponse(result, context)
            : ((ClosedUnaryInterceptorStage)_interceptor).Transform(result, context);

    internal ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
        TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
        => _kind switch
        {
            Kind.Typed => ((ISharpLinkInterceptor)_interceptor).InvokeAsync(request, context, next),
            Kind.LegacyUnary => ((ISharpLinkUnaryInterceptor)_interceptor).InvokeAsync(request, context, next),
            Kind.Request => next.InvokeAsync(((ISharpLinkRequestInterceptor)_interceptor).OnRequest(request, context)),
            Kind.Closed => ((ClosedUnaryInterceptorStage)_interceptor).Invoke(request, context, next),
            _ => next.InvokeAsync(request)
        };
}
