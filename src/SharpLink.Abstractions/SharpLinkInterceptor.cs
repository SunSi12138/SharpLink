namespace SharpLink.Abstractions;

/// <summary>Intercepts generated RPC calls on either the Client or the Server.</summary>
public interface ISharpLinkInterceptor
{
    /// <summary>Returns a local result, or returns or awaits the continuation result.</summary>
    /// <remarks>
    /// Invoke <paramref name="next"/> at most once before this stage completes.
    /// ACK and OneWay use <see cref="SharpLinkNoResponse"/>. For output streaming, the result is
    /// the <see cref="IAsyncEnumerable{T}"/> to be consumed, not a signal that enumeration has finished.
    /// </remarks>
    ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
        TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next);
}

/// <summary>Transforms the request before a generated call continues.</summary>
public interface ISharpLinkRequestInterceptor
{
    /// <summary>Returns the original or a replacement request of the same type. The framework continues the call.</summary>
    TRequest OnRequest<TRequest>(TRequest request, SharpLinkUnaryCallContext context);
}

/// <summary>Transforms a successful response as a generated call returns.</summary>
public interface ISharpLinkResponseInterceptor
{
    /// <summary>Returns the original or a replacement response of the same type.</summary>
    /// <remarks>Faults, cancellation, elapsed deadlines, ACK and OneWay do not invoke this hook.</remarks>
    TResponse OnResponse<TResponse>(TResponse response, SharpLinkUnaryCallContext context);
}
