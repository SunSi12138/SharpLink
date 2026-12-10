namespace SharpLink.Abstractions;

/// <summary>Generated-code hook for running one closed typed pipeline before the stub writes its result.</summary>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public interface IRpcGeneratedTypedServerBridge
{
    /// <summary>Starts the configured pipeline, or returns false when the generated stub should invoke directly.</summary>
    bool TryInvokeTyped<TRequest, TResult, TTerminal>(in SharpLinkTypedMethod<TRequest, TResult> method,
        long requestId, object service, TRequest request, CancellationToken cancellationToken,
        in RpcGeneratedEntryDeadline entryDeadline, TTerminal terminal, out ValueTask<TResult> result)
        where TTerminal : struct, IRpcGeneratedTypedTerminal<TRequest, TResult>;
}

/// <summary>Generated service entry. Any request streams are carried by the generated implementation, not by the interceptor handle.</summary>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public interface IRpcGeneratedTypedTerminal<TRequest, TResult>
{
    /// <summary>Invokes the service once, with the chosen payload but the original invocation facts.</summary>
    ValueTask<TResult> Invoke(object service, TRequest request, SharpLinkCallContextValue context,
        CancellationToken cancellationToken);
}

/// <summary>Supplies generated adapters for the completion receipt of ACK and OneWay methods.</summary>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public static class RpcGeneratedTypedCompletion
{
    /// <summary>Consumes the original completion exactly once and yields the typed no-result value.</summary>
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(CollectibleAwarePoolingAsyncValueTaskMethodBuilder<>))]
    public static async ValueTask<SharpLinkTypedNoResult> CompleteAsync(ValueTask completion)
    {
        await completion.ConfigureAwait(false);
        return default;
    }

    /// <summary>Consumes the final typed receipt without writing a response payload.</summary>
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(CollectibleAwarePoolingAsyncValueTaskMethodBuilder))]
    public static async ValueTask DrainAsync(ValueTask<SharpLinkTypedNoResult> completion)
        => _ = await completion.ConfigureAwait(false);

    /// <summary>Starts the original output pump with the method's context policy.
    /// The pump, not an interceptor stage, retains physical output ownership.</summary>
    public static ValueTask PumpStreamAsync<T>(IRpcGeneratedServerBridge bridge, long requestId,
        IAsyncEnumerable<T> stream, IRpcCodec<T> codec, RpcMethodDescriptor method,
        CancellationToken cancellationToken, SharpLinkTypedContextMode contextMode)
    {
        if (contextMode == SharpLinkTypedContextMode.Ambient || SharpLinkCallContext.Current is null)
            return bridge.PumpOutboundStreamAsync(requestId, 0, stream, codec, method, cancellationToken);

        // Calling an async iterator only creates it. Apply explicit context to GetEnumerator,
        // MoveNext and Dispose inside the actual pump, not just to the iterator factory.
        using var scope = SharpLinkCallContext.Push(null);
        return bridge.PumpOutboundStreamAsync(requestId, 0, stream, codec, method, cancellationToken);
    }
}
