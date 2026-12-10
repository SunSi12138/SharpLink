using System.Runtime.CompilerServices;

namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    // Mixed mode deliberately pays the old object boundary. It is a distinct state
    // so neither the legacy-only nor typed-only owner grows to support coexistence.
    private sealed class MixedClientInterceptorState<TRequest, TResult, TTerminal>(
        SharpLinkClient client,
        ClientTypedRoute<TRequest, TResult> route,
        TRequest request,
        TTerminal terminal,
        ClientInterceptorGeneration interceptors,
        ResolvedCallControl control,
        CancellationToken cancellationToken)
        : ClientInterceptorState(client, route.Method, request, interceptors, control, cancellationToken)
        where TTerminal : struct, IClientTypedTerminal<TRequest, TResult>
    {
        internal ValueTask<TPublicResult> InvokeResultAsync<TPublicResult>() => RunTypedChainAsync<TPublicResult>();
        internal ValueTask InvokeCompletionAsync() => RunVoidChainAsync();

        protected override async ValueTask<SharpLinkClientInvocationResult> InvokeTerminalAsync(
            SharpLinkClientInvocationContext context)
        {
            try
            {
                var result = await Client.InvokeClientTypedRoute(route, request, terminal, GetTerminalControl(context),
                    context.CancellationToken, poolChain: false, deadlineEnforcedByOuter: true).ConfigureAwait(false);
                MarkTerminalSucceeded(context);
                if (route.Method.Kind == RpcMethodKind.OneWay)
                    return default;
                return IsAck ? new SharpLinkClientInvocationResult(default(byte)) : new SharpLinkClientInvocationResult(result);
            }
            catch (Exception exception)
            {
                MarkTerminalFailed(context, exception);
                throw;
            }
            finally { MarkTerminalElapsed(context); }
        }

        private bool IsAck => (route.Method.Kind is RpcMethodKind.Unary or RpcMethodKind.ClientStreaming) && !route.Method.HasResponsePayload;

        protected override void ValidateResult(SharpLinkClientInvocationResult result)
        {
            if (route.Method.Kind == RpcMethodKind.OneWay)
            {
                if (result.Value is not null)
                    throw new InvalidCastException("An intercepted OneWay result must be null.");
                return;
            }
            if (IsAck)
            {
                _ = result.GetValue<byte>();
                return;
            }
            if (route.Method.Kind is RpcMethodKind.ServerStreaming or RpcMethodKind.DuplexStreaming)
            {
                if (result.Value is not TResult)
                    throw new InvalidCastException($"The intercepted result is not {typeof(TResult).FullName}.");
                return;
            }
            if (result.GetValue<TResult>() is null && !route.Method.ResponseNullable)
                throw new InvalidCastException("A non-nullable intercepted RPC response was null.");
        }
    }

    private MixedClientInterceptorState<TRequest, TResult, TTerminal> CreateMixedState<TRequest, TResult, TTerminal>(
        ClientTypedRoute<TRequest, TResult> route, TRequest request, TTerminal terminal,
        ClientInterceptorGeneration interceptors, ResolvedCallControl control, CancellationToken cancellationToken)
        where TTerminal : struct, IClientTypedTerminal<TRequest, TResult>
        => new(this, route, request, terminal, interceptors, control, cancellationToken);

    private ValueTask<TResponse> InvokeMixedUnary<TRequest, TResponse>(
        ClientTypedRoute route, TRequest request, IRpcCodec<TRequest> requestCodec, IRpcCodec<TResponse> responseCodec,
        ClientInterceptorGeneration interceptors, ResolvedCallControl control, CancellationToken cancellationToken)
    {
        if (route.Method.HasResponsePayload)
        {
            return CreateMixedState(RequireTypedRoute<TRequest, TResponse>(route), request,
                new TypedUnaryTerminal<TRequest, TResponse>(requestCodec, responseCodec), interceptors, control, cancellationToken)
                .InvokeResultAsync<TResponse>();
        }

        return CreateMixedState(RequireTypedRoute<TRequest, SharpLinkTypedNoResult>(route), request,
            new TypedUnaryAckTerminal<TRequest>(requestCodec, RequireAckCodec(responseCodec)), interceptors, control, cancellationToken)
            .InvokeResultAsync<TResponse>();
    }

    private ValueTask InvokeMixedOneWay<TRequest, TStreams>(
        ClientTypedRoute route, TRequest request, IRpcCodec<TRequest> requestCodec, TStreams streams,
        ClientInterceptorGeneration interceptors, ResolvedCallControl control, CancellationToken cancellationToken)
        where TStreams : struct, IRpcClientStreamWriter
        => CreateMixedState(RequireTypedRoute<TRequest, SharpLinkTypedNoResult>(route), request,
            new TypedOneWayTerminal<TRequest, TStreams>(requestCodec, streams), interceptors, control, cancellationToken)
            .InvokeCompletionAsync();

    private ValueTask<TResponse> InvokeMixedUpload<TRequest, TResponse, TStreams>(
        ClientTypedRoute route, TRequest request, IRpcCodec<TRequest> requestCodec,
        IRpcCodec<TResponse> responseCodec, TStreams streams, ClientInterceptorGeneration interceptors,
        ResolvedCallControl control, CancellationToken cancellationToken)
        where TStreams : struct, IRpcClientStreamWriter
    {
        if (route.Method.HasResponsePayload)
        {
            return CreateMixedState(RequireTypedRoute<TRequest, TResponse>(route), request,
                new TypedUploadTerminal<TRequest, TResponse, TStreams>(requestCodec, responseCodec, streams),
                interceptors, control, cancellationToken).InvokeResultAsync<TResponse>();
        }

        return CreateMixedState(RequireTypedRoute<TRequest, SharpLinkTypedNoResult>(route), request,
            new TypedUploadAckTerminal<TRequest, TStreams>(requestCodec, RequireAckCodec(responseCodec), streams),
            interceptors, control, cancellationToken).InvokeResultAsync<TResponse>();
    }

    private IAsyncEnumerable<TResponse> InvokeMixedOutput<TRequest, TResponse, TStreams>(
        ClientTypedRoute route, TRequest request, IRpcCodec<TRequest> requestCodec, IRpcCodec<TResponse> responseCodec,
        TStreams streams, ClientInterceptorGeneration interceptors, ResolvedCallControl control, CancellationToken cancellationToken)
        where TStreams : struct, IRpcClientStreamWriter
    {
        // Share the very same dispatcher lifetime even when legacy replaces the final stream.
        var lifetime = control.OutputLifetime ?? new NStudyServerOutputLifetime();
        try
        {
            var state = CreateMixedState(RequireTypedRoute<TRequest, IAsyncEnumerable<TResponse>>(route), request,
                new TypedOutputTerminal<TRequest, TResponse, TStreams>(requestCodec, responseCodec, streams),
                interceptors, control with { PhysicalLifetime = lifetime }, cancellationToken);
            return EnumerateMixedOutputAsync<TResponse>(state.InvokeAsync(), route.Method.ResponseNullable,
                control, cancellationToken, lifetime);
        }
        catch
        {
            lifetime.CloseConsumer();
            throw;
        }
    }

    private async IAsyncEnumerable<T> EnumerateMixedOutputAsync<T>(ValueTask<SharpLinkClientInvocationResult> selection,
        bool responseNullable, ResolvedCallControl control, CancellationToken invocationCancellation,
        NStudyServerOutputLifetime lifetime, [EnumeratorCancellation] CancellationToken enumerationCancellation = default)
    {
        try
        {
            var result = await selection.ConfigureAwait(false);
            EnsureLogicalCallProgress(control);
            var selected = result.GetValue<IAsyncEnumerable<T>>();
            await foreach (var item in EnumerateMiddlewareOutput(selected, responseNullable, control,
                               invocationCancellation, enumerationCancellation).ConfigureAwait(false))
                yield return item;
        }
        finally { lifetime.CloseConsumer(); }
    }
}
