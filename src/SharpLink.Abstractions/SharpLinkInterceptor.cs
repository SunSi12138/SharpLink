namespace SharpLink.Abstractions;

/// <summary>Intercepts generated Unary calls on either the Client or the Server.</summary>
public interface ISharpLinkInterceptor
{
    /// <summary>Returns a local result, or returns or awaits the continuation result.</summary>
    /// <remarks>
    /// Invoke <paramref name="next"/> at most once before this stage completes.
    /// For acknowledgements, the result represents completion only; see <see cref="RpcMethodDescriptor.HasResponsePayload"/>.
    /// </remarks>
    ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
        TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next);
}

/// <summary>Transforms the request before a generated Unary call continues.</summary>
public interface ISharpLinkRequestInterceptor
{
    /// <summary>Returns the original or a replacement request of the same type. The framework continues the call.</summary>
    TRequest OnRequest<TRequest>(TRequest request, SharpLinkUnaryCallContext context);
}

/// <summary>Transforms a successful response as a generated Unary call returns.</summary>
public interface ISharpLinkResponseInterceptor
{
    /// <summary>Returns the original or a replacement response of the same type.</summary>
    /// <remarks>Faults, cancellation, elapsed deadlines and acknowledgements do not invoke this hook.</remarks>
    TResponse OnResponse<TResponse>(TResponse response, SharpLinkUnaryCallContext context);
}
