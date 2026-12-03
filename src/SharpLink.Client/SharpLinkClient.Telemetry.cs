using System.Runtime.CompilerServices;

namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    // The async builder scopes the synchronous launch to a copy-on-write ExecutionContext.
    // No launch may await: the caller immediately unwraps its result. The boundary is also
    // needed without an Activity because application-owned Meter callbacks can mutate ambient
    // state. Metrics-only completion owns the existing logical count in the same observer;
    // traced calls retain the separate outer logical observer after the context is restored.
#pragma warning disable CS1998 // Deliberately synchronous async-method entry boundary.
    private async ValueTask<(ValueTask<TResponse> Invocation, bool OwnsLogicalCompletion)> StartObservedUnary<TRequest, TResponse>(
        RpcMethodDescriptor method,
        TRequest request,
        IRpcCodec<TRequest> requestCodec,
        IRpcCodec<TResponse> responseCodec,
        ClientInterceptorGeneration interceptors,
        ResolvedCallControl control,
        CancellationToken cancellationToken,
        RpcMetricIdentity? metricIdentity)
    {
        var detailMode = control.TelemetryDetailMode;
        var scope = SharpLinkTelemetry.StartClientCall(method, metricIdentity);
        TagLifetimeSource(scope, control.LifetimeSource, detailMode);
        try
        {
            ValueTask<TResponse> invocation;
            if (interceptors.Count != 0)
            {
                invocation = InvokeUnaryInterceptedAsync(
                    method, request, requestCodec, responseCodec, interceptors, control, cancellationToken);
            }
            else
            {
                invocation = InvokeUnaryWithOptionalRetryAsync(
                    method, request, requestCodec, responseCodec, control, cancellationToken);
            }
            if (!scope.IsEnabled)
                return (invocation, false);
            if (!scope.HasActivity)
                return (ObserveMetricsAndLogicalInvocation(invocation, scope), true);

            // Keep the previous trace observer and the outer logical completion boundary.
            // Only the result type closes the pooled state machine (dotnet/runtime#134983).
            if (interceptors.Count == 0 && method.HasResponsePayload && !method.IsIdempotent &&
                !typeof(TResponse).IsCollectible)
                return (ObservePooledUnaryAsync(invocation, scope), false);

            return (ObserveCallAsync(invocation, scope), false);
        }
        catch (Exception exception)
        {
            scope.Complete(exception);
            throw;
        }
    }

    private async ValueTask<(ValueTask Invocation, bool OwnsLogicalCompletion)> StartObservedOneWay<TRequest, TStreams>(
        RpcMethodDescriptor method,
        TRequest request,
        IRpcCodec<TRequest> requestCodec,
        TStreams streams,
        ClientInterceptorGeneration interceptors,
        ResolvedCallControl control,
        CancellationToken cancellationToken,
        RpcMetricIdentity? metricIdentity)
        where TStreams : struct, IRpcClientStreamWriter
    {
        var detailMode = control.TelemetryDetailMode;
        var scope = SharpLinkTelemetry.StartClientCall(method, metricIdentity);
        TagLifetimeSource(scope, control.LifetimeSource, detailMode);
        try
        {
            ValueTask invocation;
            if (interceptors.Count != 0)
            {
                invocation = InvokeOneWayInterceptedAsync(
                    method, request, requestCodec, streams, interceptors, control, cancellationToken);
            }
            else
            {
                invocation = InvokeOneWayCoreAsync(
                    method,
                    request, requestCodec, streams, control, cancellationToken);
            }
            if (!scope.IsEnabled)
                return (invocation, false);
            if (!scope.HasActivity)
                return (ObserveMetricsAndLogicalInvocation(invocation, scope), true);
            return (ObserveCallAsync(invocation, scope), false);
        }
        catch (Exception exception)
        {
            scope.Complete(exception);
            throw;
        }
    }

    private async ValueTask<(ValueTask<TResponse> Invocation, bool OwnsLogicalCompletion)> StartObservedClientStreaming<TRequest, TResponse, TStreams>(
        RpcMethodDescriptor method,
        TRequest request,
        IRpcCodec<TRequest> requestCodec,
        IRpcCodec<TResponse> responseCodec,
        TStreams streams,
        ClientInterceptorGeneration interceptors,
        ResolvedCallControl control,
        CancellationToken cancellationToken,
        RpcMetricIdentity? metricIdentity)
        where TStreams : struct, IRpcClientStreamWriter
    {
        var detailMode = control.TelemetryDetailMode;
        var scope = SharpLinkTelemetry.StartClientCall(method, metricIdentity);
        TagLifetimeSource(scope, control.LifetimeSource, detailMode);
        try
        {
            ValueTask<TResponse> invocation;
            if (interceptors.Count != 0)
            {
                invocation = InvokeClientStreamingInterceptedAsync(
                    method, request, requestCodec, responseCodec, streams, interceptors, control, cancellationToken);
            }
            else
            {
                invocation = InvokeClientStreamingCoreAsync(
                    method, request, requestCodec, responseCodec, streams, control, cancellationToken);
            }
            if (!scope.IsEnabled)
                return (invocation, false);
            if (!scope.HasActivity)
                return (ObserveMetricsAndLogicalInvocation(invocation, scope), true);
            return (ObserveCallAsync(invocation, scope), false);
        }
        catch (Exception exception)
        {
            scope.Complete(exception);
            throw;
        }
    }

#pragma warning restore CS1998

    private IAsyncEnumerable<TResponse> InvokeServerStreamingWithTelemetry<TRequest, TResponse>(
        RpcMethodDescriptor method,
        TRequest request,
        IRpcCodec<TRequest> requestCodec,
        IRpcCodec<TResponse> responseCodec,
        ClientInterceptorGeneration interceptors,
        ResolvedCallControl control,
        CancellationToken cancellationToken,
        RpcMetricIdentity? metricIdentity)
    {
        var detailMode = control.TelemetryDetailMode;
        var stream = interceptors.Count != 0
            ? InvokeServerStreamingIntercepted(
                method, request, requestCodec, responseCodec, interceptors, control, cancellationToken)
            : InvokeServerStreamingCore(
                method, request, requestCodec, responseCodec, control, cancellationToken);
        return ObserveStream(method, stream, control.LifetimeSource, detailMode, metricIdentity);
    }

    private IAsyncEnumerable<TResponse> InvokeDuplexStreamingWithTelemetry<TRequest, TResponse, TStreams>(
        RpcMethodDescriptor method,
        TRequest request,
        IRpcCodec<TRequest> requestCodec,
        IRpcCodec<TResponse> responseCodec,
        TStreams streams,
        ClientInterceptorGeneration interceptors,
        ResolvedCallControl control,
        CancellationToken cancellationToken,
        RpcMetricIdentity? metricIdentity)
        where TStreams : struct, IRpcClientStreamWriter
    {
        var detailMode = control.TelemetryDetailMode;
        var stream = interceptors.Count != 0
            ? InvokeDuplexStreamingIntercepted(
                method, request, requestCodec, responseCodec, streams, interceptors, control, cancellationToken)
            : InvokeDuplexStreamingCore(
                method, request, requestCodec, responseCodec, streams, control, cancellationToken);
        return ObserveStream(method, stream, control.LifetimeSource, detailMode, metricIdentity);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private static async ValueTask<T> ObservePooledUnaryAsync<T>(
        ValueTask<T> invocation,
        SharpLinkTelemetry.CallScope scope)
    {
        try
        {
            var result = await invocation.ConfigureAwait(false);
            scope.Complete();
            return result;
        }
        catch (Exception exception)
        {
            scope.Complete(exception);
            throw;
        }
    }

    private static async ValueTask<T> ObserveCallAsync<T>(
        ValueTask<T> invocation,
        SharpLinkTelemetry.CallScope scope)
    {
        try
        {
            var result = await invocation.ConfigureAwait(false);
            scope.Complete();
            return result;
        }
        catch (Exception exception)
        {
            scope.Complete(exception);
            throw;
        }
    }

    private static async ValueTask ObserveCallAsync(
        ValueTask invocation,
        SharpLinkTelemetry.CallScope scope)
    {
        try
        {
            await invocation.ConfigureAwait(false);
            scope.Complete();
        }
        catch (Exception exception)
        {
            scope.Complete(exception);
            throw;
        }
    }

    private static IAsyncEnumerable<T> ObserveStream<T>(
        RpcMethodDescriptor method,
        IAsyncEnumerable<T> stream,
        ClientCallLifetimeSource lifetimeSource,
        SharpLinkTelemetryDetailMode detailMode,
        RpcMetricIdentity? metricIdentity)
        => new TelemetryAsyncEnumerable<T>(method, stream, lifetimeSource, detailMode, metricIdentity);

    private sealed class TelemetryAsyncEnumerable<T>(
        RpcMethodDescriptor method,
        IAsyncEnumerable<T> stream,
        ClientCallLifetimeSource lifetimeSource,
        SharpLinkTelemetryDetailMode detailMode,
        RpcMetricIdentity? metricIdentity) : IAsyncEnumerable<T>
    {
        public IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        {
            var scope = SharpLinkTelemetry.StartClientCall(method, metricIdentity);
            TagLifetimeSource(scope, lifetimeSource, detailMode);
            try
            {
                return new TelemetryAsyncEnumerator<T>(
                    stream.GetAsyncEnumerator(cancellationToken),
                    scope);
            }
            catch (Exception exception)
            {
                scope.Complete(exception);
                throw;
            }
        }
    }

    private sealed class TelemetryAsyncEnumerator<T>(
        IAsyncEnumerator<T> enumerator,
        SharpLinkTelemetry.CallScope scope) : IAsyncEnumerator<T>
    {
        private int _terminalObserved;

        public T Current => enumerator.Current;

        public ValueTask<bool> MoveNextAsync()
        {
            try
            {
                var move = enumerator.MoveNextAsync();
                if (!move.IsCompletedSuccessfully)
                    return AwaitMoveNextAsync(move);
                var hasNext = move.Result;
                if (!hasNext)
                    Complete();
                return ValueTask.FromResult(hasNext);
            }
            catch (Exception exception)
            {
                Complete(exception);
                throw;
            }
        }

        public ValueTask DisposeAsync()
        {
            CompleteAbandoned();
            return enumerator.DisposeAsync();
        }

        private async ValueTask<bool> AwaitMoveNextAsync(ValueTask<bool> move)
        {
            try
            {
                var hasNext = await move.ConfigureAwait(false);
                if (!hasNext)
                    Complete();
                return hasNext;
            }
            catch (Exception exception)
            {
                Complete(exception);
                throw;
            }
        }

        private void Complete(Exception? exception = null)
        {
            if (Interlocked.Exchange(ref _terminalObserved, 1) == 0)
                scope.Complete(exception);
        }

        private void CompleteAbandoned()
        {
            if (Interlocked.Exchange(ref _terminalObserved, 1) != 0)
                return;

            scope.Complete(new OperationCanceledException(
                "The response stream consumer stopped before remote completion."));
            SharpLinkTelemetry.RecordAbandonedCall("client", "consumer_abandoned");
        }
    }

    private static void TagLifetimeSource(
        SharpLinkTelemetry.CallScope scope,
        ClientCallLifetimeSource lifetimeSource,
        SharpLinkTelemetryDetailMode detailMode)
    {
        if (!scope.HasActivity || detailMode != SharpLinkTelemetryDetailMode.Detailed)
            return;

        var value = lifetimeSource.ToTelemetryValue();
        if (value is not null)
            scope.SetTag("rpc.sharplink.lifetime_source", value);
    }
}
