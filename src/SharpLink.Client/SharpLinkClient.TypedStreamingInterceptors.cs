using System.Runtime.CompilerServices;

namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    private ValueTask InvokeOneWayCoreAsync<TRequest, TStreams>(RpcMethodDescriptor method, TRequest request,
        IRpcCodec<TRequest> requestCodec, TStreams streams, ResolvedCallControl control, CancellationToken cancellationToken)
        where TStreams : struct, IRpcClientStreamWriter
    {
        if (control.TypedInterceptors is not { } chain || !chain.HasCallInterceptors(in method))
            return InvokeOneWayTransportAsync(method, request, requestCodec,
                InterceptClientInput(streams, method, control, cancellationToken), control, cancellationToken);

        var terminal = new TypedOneWayTerminal<TRequest, TStreams>(this, method, requestCodec, streams, control, cancellationToken);
        return RpcGeneratedUnaryInterceptors.WriteCompletionAsync(
            RunTypedScalarAsync<TRequest, SharpLinkNoResponse, TypedOneWayTerminal<TRequest, TStreams>>(
                chain, method, request, requestCodec, control, cancellationToken, terminal));
    }

    private ValueTask<TResponse> InvokeClientStreamingCoreAsync<TRequest, TResponse, TStreams>(
        RpcMethodDescriptor method, TRequest request, IRpcCodec<TRequest> requestCodec, IRpcCodec<TResponse> responseCodec,
        TStreams streams, ResolvedCallControl control, CancellationToken cancellationToken)
        where TStreams : struct, IRpcClientStreamWriter
    {
        if (control.TypedInterceptors is not { } chain || !chain.HasCallInterceptors(in method))
            return InvokeClientStreamingTransportAsync(method, request, requestCodec, responseCodec,
                InterceptClientInput(streams, method, control, cancellationToken), control, cancellationToken);

        var terminal = new TypedUploadTerminal<TRequest, TResponse, TStreams>(
            this, method, requestCodec, responseCodec, streams, control, cancellationToken);
        return RunTypedScalarAsync<TRequest, TResponse, TypedUploadTerminal<TRequest, TResponse, TStreams>>(
            chain, method, request, requestCodec, control, cancellationToken, terminal);
    }

    private ValueTask<TResponse> RunTypedScalarAsync<TRequest, TResponse, TTerminal>(
        RpcGeneratedUnaryInterceptors chain, RpcMethodDescriptor method, TRequest request, IRpcCodec<TRequest> requestCodec,
        ResolvedCallControl control, CancellationToken cancellationToken, TTerminal terminal)
        where TTerminal : struct, IRpcGeneratedUnaryTerminal<TRequest, TResponse>
    {
        var lifetime = control.InputLifetime?.TypedInvocation;
        if (lifetime is not null && !lifetime.TryRetain())
            return ValueTask.FromException<TResponse>(new SharpLinkException(SharpLinkErrorCode.Unavailable, "RPC module is draining."));

        var context = CreateTypedStreamingContext(method, control, cancellationToken);
        ValueTask<TResponse> physical;
        try
        {
            physical = InvokeTypedGeneratedAsync<TRequest, TResponse, TTerminal>(chain, request, requestCodec, context, terminal);
        }
        catch
        {
            lifetime?.Release();
            throw;
        }

        if (lifetime is not null)
            physical = CompleteTypedUnaryModuleAsync(physical, lifetime);
        if (method.HasResponsePayload && !method.ResponseNullable && default(TResponse) is null)
            physical = ValidateTypedUnaryResponseAsync(physical);
        if (!control.Deadline.HasValue && !cancellationToken.CanBeCanceled)
            return physical;

        if (physical.IsCompletedSuccessfully && !cancellationToken.IsCancellationRequested)
            return CompleteConfiguredScalar(physical, in control);
        return WaitForConfiguredUnaryAsync(physical.AsTask(), control.Deadline, _runtimeContext.TimeProvider,
            control.LogicalCall, cancellationToken);
    }

    private static ValueTask<TResponse> InvokeTypedGeneratedAsync<TRequest, TResponse, TTerminal>(
        RpcGeneratedUnaryInterceptors chain, TRequest request, IRpcCodec<TRequest> requestCodec,
        SharpLinkUnaryCallContext context, TTerminal terminal)
        where TTerminal : struct, IRpcGeneratedUnaryTerminal<TRequest, TResponse>
    {
        if (requestCodec is IRpcGeneratedUnaryClientRequest<TRequest> projection)
            return projection.InterceptAsync<TResponse, TTerminal>(chain, request, context, terminal);
        // A hand-written codec already exposes its strongly typed request directly.
        return chain.InvokeAsync<TRequest, TResponse, TTerminal>(request, context, terminal);
    }

    private SharpLinkUnaryCallContext CreateTypedStreamingContext(RpcMethodDescriptor method,
        ResolvedCallControl control, CancellationToken cancellationToken)
        => new(method, new SharpLinkCallContextValue(null, null, control.Metadata, control.Deadline,
            _runtimeContext.TimeProvider), cancellationToken)
        { DeadlineSink = control.LogicalCall };

    private TStreams InterceptClientInput<TStreams>(TStreams streams, RpcMethodDescriptor method, ResolvedCallControl control,
        CancellationToken cancellationToken) where TStreams : struct, IRpcClientStreamWriter
        => method.HasClientStreams && control.TypedInterceptors is { HasRequestMessages: true } chain
            ? streams.WithRequestInterceptors<TStreams>(chain, CreateTypedStreamingContext(method, control, cancellationToken))
            : streams;

    private readonly struct TypedOneWayTerminal<TRequest, TStreams>(SharpLinkClient client, RpcMethodDescriptor method,
        IRpcCodec<TRequest> codec, TStreams streams, ResolvedCallControl control, CancellationToken cancellationToken)
        : IRpcGeneratedUnaryTerminal<TRequest, SharpLinkNoResponse>
        where TStreams : struct, IRpcClientStreamWriter
    {
        public ValueTask<SharpLinkNoResponse> InvokeAsync(TRequest request, SharpLinkMetadata? metadata)
        {
            var updated = control with { Metadata = metadata };
            return RpcGeneratedUnaryInterceptors.ReadCompletionAsync(client.InvokeOneWayTransportAsync(method, request, codec,
                client.InterceptClientInput(streams, method, updated, cancellationToken), updated, cancellationToken));
        }
    }

    private readonly struct TypedUploadTerminal<TRequest, TResponse, TStreams>(SharpLinkClient client, RpcMethodDescriptor method,
        IRpcCodec<TRequest> requestCodec, IRpcCodec<TResponse> responseCodec, TStreams streams, ResolvedCallControl control,
        CancellationToken cancellationToken) : IRpcGeneratedUnaryTerminal<TRequest, TResponse>
        where TStreams : struct, IRpcClientStreamWriter
    {
        public ValueTask<TResponse> InvokeAsync(TRequest request, SharpLinkMetadata? metadata)
        {
            var updated = control with { Metadata = metadata };
            return client.InvokeClientStreamingTransportAsync(method, request, requestCodec, responseCodec,
                client.InterceptClientInput(streams, method, updated, cancellationToken), updated, cancellationToken);
        }
    }
}
