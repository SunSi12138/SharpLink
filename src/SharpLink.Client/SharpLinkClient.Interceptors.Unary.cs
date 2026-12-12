namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    // The pooled generic frame is deliberately limited to the existing System
    // timed Unary experiment. Neither collectible request nor result types enter
    // this path. The caller must select an internal consuming continuation.
    internal static bool CanPoolUnaryInterceptorChain<TRequest, TResponse>(
        RpcDeadline deadline, TimeProvider timeProvider)
        => deadline.HasValue && ReferenceEquals(timeProvider, TimeProvider.System) &&
            !typeof(TRequest).IsCollectible && !typeof(TResponse).IsCollectible;

    private ValueTask<TResponse> InvokeUnaryInterceptedAsync<TRequest, TResponse>(
        RpcMethodDescriptor method,
        TRequest request,
        IRpcCodec<TRequest> requestCodec,
        IRpcCodec<TResponse> responseCodec,
        ClientInterceptorGeneration interceptors,
        ResolvedCallControl control,
        CancellationToken cancellationToken,
        bool poolChain, UnaryModuleLifetime? unaryLifetime)
        => new UnaryInterceptorState<TRequest, TResponse>(
            this, method, request, requestCodec, responseCodec, interceptors, control, cancellationToken,
            unaryLifetime).InvokeTypedAsync(poolChain);

    private sealed class UnaryInterceptorState<TRequest, TResponse> : ClientInterceptorState
    {
        private readonly RpcMethodDescriptor _method;
        private readonly TRequest _request;
        private readonly IRpcCodec<TRequest> _requestCodec;
        private readonly IRpcCodec<TResponse> _responseCodec;
        private readonly UnaryModuleLifetime? _unaryLifetime;

        public UnaryInterceptorState(
            SharpLinkClient client,
            RpcMethodDescriptor method,
            TRequest request,
            IRpcCodec<TRequest> requestCodec,
            IRpcCodec<TResponse> responseCodec,
            ClientInterceptorGeneration interceptors,
            ResolvedCallControl control,
            CancellationToken cancellationToken, UnaryModuleLifetime? unaryLifetime)
            : base(client, method, request, interceptors, control, cancellationToken)
        {
            _method = method;
            _request = request;
            _requestCodec = requestCodec;
            _responseCodec = responseCodec;
            _unaryLifetime = unaryLifetime;
        }

        public ValueTask<TResponse> InvokeTypedAsync(bool poolChain)
            => poolChain ? RunPooledTypedChainAsync<TResponse>() : RunTypedChainAsync<TResponse>();

        protected override void ValidateResult(SharpLinkClientInvocationResult result)
        {
            var value = result.GetValue<TResponse>();
            if (!Context.Method.ResponseNullable && default(TResponse) is null && value is null)
                throw new InvalidCastException("A non-nullable intercepted RPC response was null.");
        }

        protected override ValueTask<SharpLinkClientInvocationResult> InvokeTerminalAsync(
            SharpLinkClientInvocationContext context)
            // The public next delegate already requires one invocation and one
            // await or direct return. A discarded result is not returned to
            // the runtime builder cache; a conforming chain consumes it once.
            // Neither collectible generic type may close the pooled frame.
            => CanPoolUnaryInterceptorChain<TRequest, TResponse>(Deadline, Client._runtimeContext.TimeProvider)
                ? InvokePooledTerminalAsync(context)
                : InvokeOrdinaryTerminalAsync(context);

        private async ValueTask<SharpLinkClientInvocationResult> InvokeOrdinaryTerminalAsync(
            SharpLinkClientInvocationContext context)
        {
            try
            {
                var control = GetTerminalControl(context);
                var response = await Client.InvokeConfiguredUnaryAsync(
                    _method, _request, _requestCodec, _responseCodec, control, context.CancellationToken,
                    _unaryLifetime, deadlineEnforcedOutside: true).ConfigureAwait(false);
                MarkTerminalSucceeded(context);
                return new SharpLinkClientInvocationResult(response);
            }
            catch (Exception exception)
            {
                MarkTerminalFailed(context, exception);
                throw;
            }
            finally
            {
                MarkTerminalElapsed(context);
            }
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        private async ValueTask<SharpLinkClientInvocationResult> InvokePooledTerminalAsync(
            SharpLinkClientInvocationContext context)
        {
            try
            {
                var control = GetTerminalControl(context);
                var response = await Client.InvokeConfiguredUnaryAsync(
                    _method, _request, _requestCodec, _responseCodec, control, context.CancellationToken,
                    _unaryLifetime, deadlineEnforcedOutside: true).ConfigureAwait(false);
                MarkTerminalSucceeded(context);
                return new SharpLinkClientInvocationResult(response);
            }
            catch (Exception exception)
            {
                MarkTerminalFailed(context, exception);
                throw;
            }
            finally
            {
                MarkTerminalElapsed(context);
            }
        }
    }
}
