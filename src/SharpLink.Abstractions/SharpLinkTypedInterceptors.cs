using System.Runtime.CompilerServices;

namespace SharpLink.Abstractions;

/// <summary>Transforms requests of exactly <typeparamref name="TRequest"/>.</summary>
public interface ISharpLinkRequestInterceptor<TRequest>
{
    /// <summary>Returns the original or a replacement request; the framework continues the call.</summary>
    TRequest OnRequest(TRequest request, SharpLinkUnaryCallContext context);
}

/// <summary>Transforms successful responses of exactly <typeparamref name="TResponse"/>.</summary>
public interface ISharpLinkResponseInterceptor<TResponse>
{
    /// <summary>Returns the original or a replacement response.</summary>
    TResponse OnResponse(TResponse response, SharpLinkUnaryCallContext context);
}

/// <summary>Wraps calls with a fixed request type and an open response type.</summary>
public interface ISharpLinkInterceptorForRequest<TRequest>
{
    /// <summary>Returns a local result, or returns or awaits <paramref name="next"/> at most once.</summary>
    ValueTask<TResponse> InvokeAsync<TResponse>(
        TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next);
}

/// <summary>Wraps calls with an open request type and a fixed response type.</summary>
public interface ISharpLinkInterceptorForResponse<TResponse>
{
    /// <summary>Returns a local result, or returns or awaits <paramref name="next"/> at most once.</summary>
    ValueTask<TResponse> InvokeAsync<TRequest>(
        TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next);
}

/// <summary>Wraps calls with exactly the specified request and response types.</summary>
public interface ISharpLinkInterceptor<TRequest, TResponse>
{
    /// <summary>Returns a local result, or returns or awaits <paramref name="next"/> at most once.</summary>
    ValueTask<TResponse> InvokeAsync(
        TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next);
}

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
    public static SharpLinkInterceptorRegistration Request(ISharpLinkRequestInterceptor interceptor)
        => new(new UnaryInterceptorStage(Require(interceptor)));

    /// <summary>Creates an open response-transform registration.</summary>
    public static SharpLinkInterceptorRegistration Response(ISharpLinkResponseInterceptor interceptor)
        => new(new UnaryInterceptorStage(Require(interceptor)));

    /// <summary>Creates an exact request-type transform registration.</summary>
    public static SharpLinkInterceptorRegistration Request<TRequest>(ISharpLinkRequestInterceptor<TRequest> interceptor)
        => new(new UnaryInterceptorStage(new RequestStage<TRequest>(Require(interceptor))));

    /// <summary>Creates an exact response-type transform registration.</summary>
    public static SharpLinkInterceptorRegistration Response<TResponse>(ISharpLinkResponseInterceptor<TResponse> interceptor)
        => new(new UnaryInterceptorStage(new ResponseStage<TResponse>(Require(interceptor))));

    /// <summary>Creates a registration for a fixed request and any response.</summary>
    public static SharpLinkInterceptorRegistration AroundRequest<TRequest>(ISharpLinkInterceptorForRequest<TRequest> interceptor)
        => new(new UnaryInterceptorStage(new AroundRequestStage<TRequest>(Require(interceptor))));

    /// <summary>Creates a registration for any request and a fixed response.</summary>
    public static SharpLinkInterceptorRegistration AroundResponse<TResponse>(ISharpLinkInterceptorForResponse<TResponse> interceptor)
        => new(new UnaryInterceptorStage(new AroundResponseStage<TResponse>(Require(interceptor))));

    /// <summary>Creates an around registration for a fixed request and response.</summary>
    public static SharpLinkInterceptorRegistration Around<TRequest, TResponse>(ISharpLinkInterceptor<TRequest, TResponse> interceptor)
        => new(new UnaryInterceptorStage(new AroundPairStage<TRequest, TResponse>(Require(interceptor))));

    /// <summary>Transforms each item read from a client input stream, before sending or before handler delivery.</summary>
    public static SharpLinkInterceptorRegistration RequestMessages(ISharpLinkRequestInterceptor interceptor)
        => new(new UnaryInterceptorStage(Require(interceptor), UnaryInterceptorStage.MessageDirection.Request));

    /// <summary>Transforms items of exactly <typeparamref name="T"/> from client input streams.</summary>
    public static SharpLinkInterceptorRegistration RequestMessages<T>(ISharpLinkRequestInterceptor<T> interceptor)
        => new(new UnaryInterceptorStage(new RequestStage<T>(Require(interceptor)), UnaryInterceptorStage.MessageDirection.Request));

    /// <summary>Transforms each item from a server output stream, before sending or before caller delivery.</summary>
    public static SharpLinkInterceptorRegistration ResponseMessages(ISharpLinkResponseInterceptor interceptor)
        => new(new UnaryInterceptorStage(Require(interceptor), UnaryInterceptorStage.MessageDirection.Response));

    /// <summary>Transforms items of exactly <typeparamref name="T"/> from server output streams.</summary>
    public static SharpLinkInterceptorRegistration ResponseMessages<T>(ISharpLinkResponseInterceptor<T> interceptor)
        => new(new UnaryInterceptorStage(new ResponseStage<T>(Require(interceptor)), UnaryInterceptorStage.MessageDirection.Response));

    private static T Require<T>(T interceptor) where T : class
        => interceptor ?? throw new ArgumentNullException(nameof(interceptor));

    private sealed class RequestStage<T>(ISharpLinkRequestInterceptor<T> interceptor) : ClosedUnaryInterceptorStage(typeof(T), null)
    {
        internal override ValueTask<TResponse> Invoke<TRequest, TResponse>(TRequest request,
            SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
            => next.InvokeAsync(TransformRequest(request, context));

        internal override TRequest TransformRequest<TRequest>(TRequest request, SharpLinkUnaryCallContext context)
        {
            var value = interceptor.OnRequest(Unsafe.As<TRequest, T>(ref request), context);
            return Unsafe.As<T, TRequest>(ref value);
        }
    }

    private sealed class ResponseStage<T>(ISharpLinkResponseInterceptor<T> interceptor) : ClosedUnaryInterceptorStage(null, typeof(T))
    {
        internal override bool IsResponseOnly => true;

        internal override TResponse Transform<TResponse>(TResponse response, SharpLinkUnaryCallContext context)
        {
            var value = interceptor.OnResponse(Unsafe.As<TResponse, T>(ref response), context);
            return Unsafe.As<T, TResponse>(ref value);
        }
    }

    private sealed class AroundRequestStage<T>(ISharpLinkInterceptorForRequest<T> interceptor) : ClosedUnaryInterceptorStage(typeof(T), null)
    {
        internal override ValueTask<TResponse> Invoke<TRequest, TResponse>(TRequest request,
            SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
            => interceptor.InvokeAsync(Unsafe.As<TRequest, T>(ref request), context,
                Unsafe.As<SharpLinkUnaryNext<TRequest, TResponse>, SharpLinkUnaryNext<T, TResponse>>(ref next));
    }

    private sealed class AroundResponseStage<T>(ISharpLinkInterceptorForResponse<T> interceptor) : ClosedUnaryInterceptorStage(null, typeof(T))
    {
        internal override ValueTask<TResponse> Invoke<TRequest, TResponse>(TRequest request,
            SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
        {
            var result = interceptor.InvokeAsync(request, context,
                Unsafe.As<SharpLinkUnaryNext<TRequest, TResponse>, SharpLinkUnaryNext<TRequest, T>>(ref next));
            return Unsafe.As<ValueTask<T>, ValueTask<TResponse>>(ref result);
        }
    }

    private sealed class AroundPairStage<TIn, TOut>(ISharpLinkInterceptor<TIn, TOut> interceptor)
        : ClosedUnaryInterceptorStage(typeof(TIn), typeof(TOut))
    {
        internal override ValueTask<TResponse> Invoke<TRequest, TResponse>(TRequest request,
            SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
        {
            var result = interceptor.InvokeAsync(Unsafe.As<TRequest, TIn>(ref request), context,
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
