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
        TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
        => next.InvokeAsync(request);

    /// <summary>Transforms a request when registered with Request or RequestMessages.</summary>
    TRequest OnRequest<TRequest>(TRequest request, SharpLinkUnaryCallContext context) => request;

    /// <summary>Transforms a successful response when registered with Response or ResponseMessages.</summary>
    TResponse OnResponse<TResponse>(TResponse response, SharpLinkUnaryCallContext context) => response;
}
