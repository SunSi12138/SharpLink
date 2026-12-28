using System.Runtime.CompilerServices;

namespace SharpLink.Abstractions;

/// <summary>A reusable definition of one global or exact-type interceptor registration.</summary>
public sealed class SharpLinkInterceptorRegistration
{
    internal UnaryInterceptorStage Stage { get; }

    private SharpLinkInterceptorRegistration(UnaryInterceptorStage stage) => Stage = stage;
    internal static SharpLinkInterceptorRegistration FromStage(UnaryInterceptorStage stage) => new(stage);

    /// <summary>Creates an open around-interceptor registration.</summary>
    public static SharpLinkInterceptorRegistration Around(ISharpLinkInterceptor interceptor)
        => new(new UnaryInterceptorStage(Require(interceptor)));

    /// <summary>Creates an open request-transform registration.</summary>
    public static SharpLinkInterceptorRegistration Request(ISharpLinkInterceptor interceptor)
        => new(UnaryInterceptorStage.Request(Require(interceptor)));

    /// <summary>Creates an open response-transform registration.</summary>
    public static SharpLinkInterceptorRegistration Response(ISharpLinkInterceptor interceptor)
        => new(UnaryInterceptorStage.Response(Require(interceptor)));

    /// <summary>Creates an exact request-type transform registration.</summary>
    public static SharpLinkInterceptorRegistration Request<TRequest>(Func<TRequest, SharpLinkUnaryCallContext, TRequest> interceptor)
        => new(new UnaryInterceptorStage(new RequestStage<TRequest>(Require(interceptor))));

    /// <summary>Creates an exact response-type transform registration.</summary>
    public static SharpLinkInterceptorRegistration Response<TResponse>(Func<TResponse, SharpLinkUnaryCallContext, TResponse> interceptor)
        => new(new UnaryInterceptorStage(new ResponseStage<TResponse>(Require(interceptor))));

    /// <summary>Creates a registration for a fixed request and any response.</summary>
    public static SharpLinkInterceptorRegistration AroundRequest<TRequest>(ISharpLinkInterceptor interceptor)
        => new(new UnaryInterceptorStage(new FilteredStage(Require(interceptor), typeof(TRequest), null)));

    /// <summary>Creates a registration for any request and a fixed response.</summary>
    public static SharpLinkInterceptorRegistration AroundResponse<TResponse>(ISharpLinkInterceptor interceptor)
        => new(new UnaryInterceptorStage(new FilteredStage(Require(interceptor), null, typeof(TResponse))));

    /// <summary>Creates an around registration for a fixed request and response.</summary>
    public static SharpLinkInterceptorRegistration Around<TRequest, TResponse>(
        Func<TRequest, SharpLinkUnaryCallContext, SharpLinkUnaryNext<TRequest, TResponse>, ValueTask<TResponse>> interceptor)
        => new(new UnaryInterceptorStage(new AroundPairStage<TRequest, TResponse>(Require(interceptor))));

    /// <summary>Transforms each item read from a client input stream, before sending or before handler delivery.</summary>
    public static SharpLinkInterceptorRegistration RequestMessages(ISharpLinkInterceptor interceptor)
        => new(UnaryInterceptorStage.Request(Require(interceptor), UnaryInterceptorStage.MessageDirection.Request));

    /// <summary>Transforms items of exactly <typeparamref name="T"/> from client input streams.</summary>
    public static SharpLinkInterceptorRegistration RequestMessages<T>(Func<T, SharpLinkUnaryCallContext, T> interceptor)
        => new(new UnaryInterceptorStage(new RequestStage<T>(Require(interceptor)), UnaryInterceptorStage.MessageDirection.Request));

    /// <summary>Transforms each item from a server output stream, before sending or before caller delivery.</summary>
    public static SharpLinkInterceptorRegistration ResponseMessages(ISharpLinkInterceptor interceptor)
        => new(UnaryInterceptorStage.Response(Require(interceptor), UnaryInterceptorStage.MessageDirection.Response));

    /// <summary>Transforms items of exactly <typeparamref name="T"/> from server output streams.</summary>
    public static SharpLinkInterceptorRegistration ResponseMessages<T>(Func<T, SharpLinkUnaryCallContext, T> interceptor)
        => new(new UnaryInterceptorStage(new ResponseStage<T>(Require(interceptor)), UnaryInterceptorStage.MessageDirection.Response));

    private static T Require<T>(T interceptor) where T : class
        => interceptor ?? throw new ArgumentNullException(nameof(interceptor));

    private sealed class RequestStage<T>(Func<T, SharpLinkUnaryCallContext, T> interceptor) : ClosedUnaryInterceptorStage(typeof(T), null)
    {
        internal override ValueTask<TResponse> Invoke<TRequest, TResponse>(TRequest request,
            SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
            => next.InvokeAsync(TransformRequest(request, context));

        internal override TRequest TransformRequest<TRequest>(TRequest request, SharpLinkUnaryCallContext context)
        {
            var value = interceptor(Unsafe.As<TRequest, T>(ref request), context);
            return Unsafe.As<T, TRequest>(ref value);
        }
    }

    private sealed class ResponseStage<T>(Func<T, SharpLinkUnaryCallContext, T> interceptor) : ClosedUnaryInterceptorStage(null, typeof(T))
    {
        internal override bool IsResponseOnly => true;

        internal override TResponse Transform<TResponse>(TResponse response, SharpLinkUnaryCallContext context)
        {
            var value = interceptor(Unsafe.As<TResponse, T>(ref response), context);
            return Unsafe.As<T, TResponse>(ref value);
        }
    }

    private sealed class FilteredStage(ISharpLinkInterceptor interceptor, Type? requestType, Type? responseType)
        : ClosedUnaryInterceptorStage(requestType, responseType)
    {
        internal override ValueTask<TResponse> Invoke<TRequest, TResponse>(TRequest request,
            SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
            => interceptor.InvokeAsync(request, context, next);
    }

    private sealed class AroundPairStage<TIn, TOut>(
        Func<TIn, SharpLinkUnaryCallContext, SharpLinkUnaryNext<TIn, TOut>, ValueTask<TOut>> interceptor)
        : ClosedUnaryInterceptorStage(typeof(TIn), typeof(TOut))
    {
        internal override ValueTask<TResponse> Invoke<TRequest, TResponse>(TRequest request,
            SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
        {
            var result = interceptor(Unsafe.As<TRequest, TIn>(ref request), context,
                Unsafe.As<SharpLinkUnaryNext<TRequest, TResponse>, SharpLinkUnaryNext<TIn, TOut>>(ref next));
            return Unsafe.As<ValueTask<TOut>, ValueTask<TResponse>>(ref result);
        }
    }
}

// The immutable plan selects these adapters only for exact CLR type matches.
internal abstract class ClosedUnaryInterceptorStage(Type? request, Type? response)
{
    internal bool Matches(Type requestType, Type? responseType)
        => (request is null || request == requestType) && (response is null || response == responseType);

    internal virtual bool IsResponseOnly => false;

    internal virtual ValueTask<TResponse> Invoke<TRequest, TResponse>(TRequest request,
        SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next) => next.InvokeAsync(request);

    internal virtual TRequest TransformRequest<TRequest>(TRequest request, SharpLinkUnaryCallContext context) => request;
    internal virtual TResponse Transform<TResponse>(TResponse response, SharpLinkUnaryCallContext context) => response;
}
