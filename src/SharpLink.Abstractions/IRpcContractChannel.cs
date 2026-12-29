namespace SharpLink.Abstractions.Generated;

/// <summary>A channel bound to one local RPC contract. Prepare it before the first call.</summary>
public interface IRpcContractChannel
{
    /// <summary>Gets the client-owned runtime context.</summary>
    IRpcRuntimeContext RuntimeContext { get; }

    /// <summary>Prepares this channel on the current Ready connection within a finite timeout.</summary>
    /// <exception cref="SharpLinkException">Exceeding a binding slot, method route, frame size or send queue limit returns
    /// <see cref="SharpLinkErrorCode.ResourceExhausted"/> with
    /// <see cref="SharpLinkErrorDetails.ResourceExhausted.PreparedBindingCapacity"/>.</exception>
    ValueTask PrepareAsync(TimeSpan timeout, CancellationToken cancellationToken = default);

    /// <summary>Invokes a unary method of this contract.</summary>
    ValueTask<TResponse> InvokeUnaryAsync<TRequest, TResponse>(RpcMethodDescriptor method, in TRequest request,
        IRpcCodec<TRequest> requestCodec, IRpcCodec<TResponse> responseCodec, SharpLinkMetadata? metadata,
        CancellationToken cancellationToken = default, SharpLinkParentDeadline parentDeadline = default);

    /// <summary>Invokes a Unary on this prepared channel under the supplied server call's remaining deadline.</summary>
    /// <remarks>Only the deadline caps this individual call. Authentication, session identity and parent metadata
    /// are not copied to the request. The normal method timeout and channel metadata still apply.</remarks>
    ValueTask<TResponse> InvokeChildUnaryAsync<TRequest, TResponse>(RpcMethodDescriptor method, in TRequest request,
        IRpcCodec<TRequest> requestCodec, IRpcCodec<TResponse> responseCodec, in SharpLinkCallContextValue parent,
        SharpLinkMetadata? metadata = null, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("This channel does not implement explicit parent deadlines.");

    /// <summary>Invokes a one-way method of this contract, optionally with typed client input.</summary>
    ValueTask InvokeOneWayAsync<TRequest, TStreams>(RpcMethodDescriptor method, in TRequest request,
        IRpcCodec<TRequest> requestCodec, in TStreams streams, SharpLinkMetadata? metadata,
        CancellationToken cancellationToken = default, SharpLinkParentDeadline parentDeadline = default) where TStreams : struct, IRpcClientStreamWriter;

    /// <summary>Invokes a client-streaming method of this contract.</summary>
    ValueTask<TResponse> InvokeClientStreamingAsync<TRequest, TResponse, TStreams>(RpcMethodDescriptor method,
        in TRequest request, IRpcCodec<TRequest> requestCodec, IRpcCodec<TResponse> responseCodec, in TStreams streams,
        SharpLinkMetadata? metadata, CancellationToken cancellationToken = default, SharpLinkParentDeadline parentDeadline = default) where TStreams : struct, IRpcClientStreamWriter;

    /// <summary>Invokes a server-streaming method of this contract.</summary>
    IAsyncEnumerable<TResponse> InvokeServerStreamingAsync<TRequest, TResponse>(RpcMethodDescriptor method,
        in TRequest request, IRpcCodec<TRequest> requestCodec, IRpcCodec<TResponse> responseCodec,
        SharpLinkMetadata? metadata, CancellationToken cancellationToken = default, SharpLinkParentDeadline parentDeadline = default);

    /// <summary>Invokes a duplex method of this contract.</summary>
    IAsyncEnumerable<TResponse> InvokeDuplexStreamingAsync<TRequest, TResponse, TStreams>(RpcMethodDescriptor method,
        in TRequest request, IRpcCodec<TRequest> requestCodec, IRpcCodec<TResponse> responseCodec, in TStreams streams,
        SharpLinkMetadata? metadata, CancellationToken cancellationToken = default, SharpLinkParentDeadline parentDeadline = default) where TStreams : struct, IRpcClientStreamWriter;
}

/// <summary>Identifies a specific local registration of a contract on its issuing client.</summary>
public sealed class RpcLocalContract
{
    internal RpcLocalContract(Guid issuer, long generation, long contractId, RpcHash128 hash)
        => (Issuer, Generation, ContractId, Hash) = (issuer, generation, contractId, hash);

    internal Guid Issuer { get; }
    internal long Generation { get; }
    internal long ContractId { get; }
    internal RpcHash128 Hash { get; }
}
