using System.ComponentModel;

namespace SharpLink.Abstractions;

/// <summary>Projects a generated Client request to its business argument types.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public interface IRpcGeneratedUnaryClientRequest<TWire>
{
    /// <summary>Invokes the chain with a generated projection, retaining the original wire codec.</summary>
    ValueTask<TResponse> InterceptAsync<TResponse, TTerminal>(RpcGeneratedUnaryInterceptors chain,
        TWire request, SharpLinkUnaryCallContext context, TTerminal terminal)
        where TTerminal : struct, IRpcGeneratedUnaryTerminal<TWire, TResponse>;
}

/// <summary>Starts a generated Server Unary chain, when configured.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public interface IRpcGeneratedUnaryServerBridge
{
    /// <summary>Whether this Server has a Unary chain to invoke.</summary>
    bool HasUnaryInterceptors { get; }

    /// <summary>Runs the registered chain and returns its typed result.</summary>
    ValueTask<TResponse> InvokeUnary<TRequest, TResponse, TTerminal>(in RpcMethodDescriptor method, TRequest request,
        CancellationToken cancellationToken, in RpcGeneratedEntryDeadline deadline,
        TTerminal terminal)
        where TTerminal : struct, IRpcGeneratedUnaryTerminal<TRequest, TResponse>;
}

/// <summary>Calls the generated Unary terminal without a per-call delegate.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public interface IRpcGeneratedUnaryTerminal<TRequest, TResponse>
{
    /// <summary>Enters the original RPC operation using the supplied payload.</summary>
    ValueTask<TResponse> InvokeAsync(TRequest request);
}

/// <summary>The immutable, instance-wide Unary chain passed to generated code.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class RpcGeneratedUnaryInterceptors
{
    private readonly ISharpLinkUnaryInterceptor[] _stages;
    private readonly bool _detachedResults;

    internal RpcGeneratedUnaryInterceptors(ISharpLinkUnaryInterceptor[] stages, bool detachedResults = false)
        => (_stages, _detachedResults) = (stages, detachedResults);

    /// <summary>Runs the registered chain with the generated request and terminal types.</summary>
    public ValueTask<TResponse> InvokeAsync<TRequest, TResponse, TTerminal>(
        TRequest request, SharpLinkUnaryCallContext context, TTerminal terminal)
        where TTerminal : struct, IRpcGeneratedUnaryTerminal<TRequest, TResponse>
        => UnaryStageLease<TRequest, TResponse, TTerminal>.Run(_stages, request, context, terminal, _detachedResults);

    /// <summary>Projects an acknowledgement into the Unary result slot without adding a wire payload.</summary>
    public static async ValueTask<byte> ReadAcknowledgementAsync(ValueTask completion)
    {
        await completion.ConfigureAwait(false);
        return 0;
    }

    /// <summary>Consumes the projected acknowledgement without serializing it.</summary>
    public static async ValueTask WriteAcknowledgementAsync(ValueTask<byte> completion)
        => _ = await completion.ConfigureAwait(false);
}
