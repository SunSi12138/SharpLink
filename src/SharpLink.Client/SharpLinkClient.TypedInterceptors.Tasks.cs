namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    private ValueTask<TResponse> InvokeTypedUnary<TRequest, TResponse>(
        ClientTypedRoute route, TRequest request,
        IRpcCodec<TRequest> requestCodec, IRpcCodec<TResponse> responseCodec,
        ResolvedCallControl control, CancellationToken cancellationToken, bool poolFrames)
    {
        if (route.Method.HasResponsePayload)
        {
            return InvokeClientTypedRoute(RequireTypedRoute<TRequest, TResponse>(route), request,
                new TypedUnaryTerminal<TRequest, TResponse>(requestCodec, responseCodec), control, cancellationToken, poolFrames);
        }

        return FromTypedCompletion<TResponse>(InvokeClientTypedRoute(
            RequireTypedRoute<TRequest, SharpLinkTypedNoResult>(route), request,
            new TypedUnaryAckTerminal<TRequest>(requestCodec, RequireAckCodec(responseCodec)),
            control, cancellationToken, poolFrames));
    }

    private ValueTask InvokeTypedOneWay<TRequest, TStreams>(
        ClientTypedRoute route, TRequest request, IRpcCodec<TRequest> requestCodec, TStreams streams,
        ResolvedCallControl control, CancellationToken cancellationToken)
        where TStreams : struct, IRpcClientStreamWriter
        => DrainTypedCompletion(InvokeClientTypedRoute(RequireTypedRoute<TRequest, SharpLinkTypedNoResult>(route),
            request, new TypedOneWayTerminal<TRequest, TStreams>(requestCodec, streams), control, cancellationToken, poolChain: false));

    private ValueTask<TResponse> InvokeTypedUpload<TRequest, TResponse, TStreams>(
        ClientTypedRoute route, TRequest request, IRpcCodec<TRequest> requestCodec,
        IRpcCodec<TResponse> responseCodec, TStreams streams, ResolvedCallControl control, CancellationToken cancellationToken)
        where TStreams : struct, IRpcClientStreamWriter
    {
        if (route.Method.HasResponsePayload)
        {
            return InvokeClientTypedRoute(RequireTypedRoute<TRequest, TResponse>(route), request,
                new TypedUploadTerminal<TRequest, TResponse, TStreams>(requestCodec, responseCodec, streams),
                control, cancellationToken, poolChain: false);
        }

        return FromTypedCompletion<TResponse>(InvokeClientTypedRoute(
            RequireTypedRoute<TRequest, SharpLinkTypedNoResult>(route), request,
            new TypedUploadAckTerminal<TRequest, TStreams>(requestCodec, RequireAckCodec(responseCodec), streams),
            control, cancellationToken, poolChain: false));
    }

    private readonly struct TypedUnaryTerminal<TRequest, TResponse>(
        IRpcCodec<TRequest> requestCodec, IRpcCodec<TResponse> responseCodec) : IClientTypedTerminal<TRequest, TResponse>
    {
        public ValueTask<TResponse> Invoke(SharpLinkClient client, RpcMethodDescriptor method, TRequest request,
            ResolvedCallControl control, CancellationToken cancellationToken)
            => client.InvokeUnaryWithOptionalRetryAsync(method, request, requestCodec, responseCodec, control, cancellationToken);
    }

    private readonly struct TypedUnaryAckTerminal<TRequest>(
        IRpcCodec<TRequest> requestCodec, IRpcCodec<byte> responseCodec) : IClientTypedTerminal<TRequest, SharpLinkTypedNoResult>
    {
        public ValueTask<SharpLinkTypedNoResult> Invoke(SharpLinkClient client, RpcMethodDescriptor method, TRequest request,
            ResolvedCallControl control, CancellationToken cancellationToken)
            => ToTypedCompletion(client.InvokeUnaryWithOptionalRetryAsync(method, request, requestCodec, responseCodec, control, cancellationToken));
    }

    private readonly struct TypedOneWayTerminal<TRequest, TStreams>(
        IRpcCodec<TRequest> requestCodec, TStreams streams) : IClientTypedTerminal<TRequest, SharpLinkTypedNoResult>
        where TStreams : struct, IRpcClientStreamWriter
    {
        public ValueTask<SharpLinkTypedNoResult> Invoke(SharpLinkClient client, RpcMethodDescriptor method, TRequest request,
            ResolvedCallControl control, CancellationToken cancellationToken)
            => ToTypedCompletion(client.InvokeOneWayCoreAsync(method, request, requestCodec, streams, control, cancellationToken));
    }

    private readonly struct TypedUploadTerminal<TRequest, TResponse, TStreams>(
        IRpcCodec<TRequest> requestCodec, IRpcCodec<TResponse> responseCodec, TStreams streams) : IClientTypedTerminal<TRequest, TResponse>
        where TStreams : struct, IRpcClientStreamWriter
    {
        public ValueTask<TResponse> Invoke(SharpLinkClient client, RpcMethodDescriptor method, TRequest request,
            ResolvedCallControl control, CancellationToken cancellationToken)
            => client.InvokeClientStreamingCoreAsync(method, request, requestCodec, responseCodec, streams, control, cancellationToken);
    }

    private readonly struct TypedUploadAckTerminal<TRequest, TStreams>(
        IRpcCodec<TRequest> requestCodec, IRpcCodec<byte> responseCodec, TStreams streams) : IClientTypedTerminal<TRequest, SharpLinkTypedNoResult>
        where TStreams : struct, IRpcClientStreamWriter
    {
        public ValueTask<SharpLinkTypedNoResult> Invoke(SharpLinkClient client, RpcMethodDescriptor method, TRequest request,
            ResolvedCallControl control, CancellationToken cancellationToken)
            => ToTypedCompletion(client.InvokeClientStreamingCoreAsync(method, request, requestCodec, responseCodec, streams, control, cancellationToken));
    }

    private static IRpcCodec<byte> RequireAckCodec<TResponse>(IRpcCodec<TResponse> codec)
        => typeof(TResponse) == typeof(byte) && codec is IRpcCodec<byte> ack
            ? ack : throw new InvalidOperationException("A no-result method must use its generated ACK completion.");

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private static async ValueTask<SharpLinkTypedNoResult> ToTypedCompletion(ValueTask<byte> pending)
    {
        _ = await pending.ConfigureAwait(false);
        return default;
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private static async ValueTask<SharpLinkTypedNoResult> ToTypedCompletion(ValueTask pending)
    {
        await pending.ConfigureAwait(false);
        return default;
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private static async ValueTask<TResponse> FromTypedCompletion<TResponse>(ValueTask<SharpLinkTypedNoResult> pending)
    {
        _ = await pending.ConfigureAwait(false);
        // RequireAckCodec validated the transport's byte result before the operation started.
        return default!;
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private static async ValueTask DrainTypedCompletion(ValueTask<SharpLinkTypedNoResult> pending)
        => _ = await pending.ConfigureAwait(false);
}
