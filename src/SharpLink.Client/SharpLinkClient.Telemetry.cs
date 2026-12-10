using System.Runtime.CompilerServices;

namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    // The async builder scopes the synchronous launch to a copy-on-write ExecutionContext.
    // No launch may await: the caller immediately unwraps its result, the original observed
    // RPC ValueTask. Its observer retains the RPC context; only the launch context is restored.
#pragma warning disable CS1998 // Deliberately synchronous async-method entry boundary.
    private async ValueTask<(ValueTask<TResponse> Result, bool OwnsLogicalRelease)> StartObservedUnary<TRequest, TResponse>(
        RpcMethodDescriptor method,
        TRequest request,
        IRpcCodec<TRequest> requestCodec,
        IRpcCodec<TResponse> responseCodec,
        ClientInterceptorGeneration interceptors,
        ResolvedCallControl control,
        CancellationToken cancellationToken,
        RpcMetricIdentity? metricIdentity, ClientTypedRoute? typed, bool poolTyped)
    {
        var detailMode = control.TelemetryDetailMode;
        var scope = SharpLinkTelemetry.StartClientCall(method, metricIdentity);
        TagLifetimeSource(scope, control.LifetimeSource, detailMode);
        try
        {
            ValueTask<TResponse> invocation;
            if (typed is not null)
            {
                invocation = interceptors.Count == 0
                    ? InvokeTypedUnary(typed, request, requestCodec, responseCodec, control, cancellationToken, poolTyped)
                    : InvokeMixedUnary(typed, request, requestCodec, responseCodec, interceptors, control, cancellationToken);
                if (poolTyped && typed.Registration.Module is null && !control.Deadline.HasValue &&
                    !scope.HasActivity && !invocation.IsCompleted)
                {
                    // Keep completion in the observation launch context. Only the layer that
                    // consumes the typed source also releases the logical invocation.
                    return (ObserveAndReleasePendingTypedUnaryAsync(this, invocation, scope), true);
                }
            }
            else if (interceptors.Count != 0)
            {
                invocation = InvokeUnaryInterceptedAsync(
                    method, request, requestCodec, responseCodec, interceptors, control, cancellationToken,
                    CanPoolUnaryInterceptorChain<TRequest, TResponse>(control.Deadline, _runtimeContext.TimeProvider));
                // ObserveCallAsync below always consumes the inner result, even
                // if it has already completed or the public caller abandons it.
            }
            else
            {
                invocation = InvokeUnaryWithOptionalRetryAsync(
                    method, request, requestCodec, responseCodec, control, cancellationToken);
                // Only the result type closes the pooled state machine. A collectible result
                // must not enter the builder's thread-static cache (dotnet/runtime#134983).
                // Reuse the existing observer for an enabled retry with no actual Activity.
                // Do not fuse it with logical invocation release or bypass it on listener detach.
                if (method.HasResponsePayload &&
                    (!method.IsIdempotent ||
                     (control.RetryGeneration is { Enabled: true } && !scope.HasActivity &&
                      !ReferenceEquals(control.SiteForDispatch, NStudyPreparedSite.Unprepared))) &&
                    !typeof(TResponse).IsCollectible)
                    return (ObservePooledUnaryAsync(invocation, scope), false);
            }
            return (ObserveCallAsync(invocation, scope), false);
        }
        catch (Exception exception)
        {
            scope.Complete(exception);
            throw;
        }
    }

    private async ValueTask<ValueTask> StartObservedOneWay<TRequest, TStreams>(
        RpcMethodDescriptor method,
        TRequest request,
        IRpcCodec<TRequest> requestCodec,
        TStreams streams,
        ClientInterceptorGeneration interceptors,
        ResolvedCallControl control,
        CancellationToken cancellationToken,
        RpcMetricIdentity? metricIdentity, ClientTypedRoute? typed)
        where TStreams : struct, IRpcClientStreamWriter
    {
        var detailMode = control.TelemetryDetailMode;
        var scope = SharpLinkTelemetry.StartClientCall(method, metricIdentity);
        TagLifetimeSource(scope, control.LifetimeSource, detailMode);
        try
        {
            ValueTask invocation;
            if (typed is not null)
                invocation = interceptors.Count == 0
                    ? InvokeTypedOneWay(typed, request, requestCodec, streams, control, cancellationToken)
                    : InvokeMixedOneWay(typed, request, requestCodec, streams, interceptors, control, cancellationToken);
            else if (interceptors.Count != 0)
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
            return ObserveCallAsync(invocation, scope);
        }
        catch (Exception exception)
        {
            scope.Complete(exception);
            throw;
        }
    }

    private async ValueTask<ValueTask<TResponse>> StartObservedClientStreaming<TRequest, TResponse, TStreams>(
        RpcMethodDescriptor method,
        TRequest request,
        IRpcCodec<TRequest> requestCodec,
        IRpcCodec<TResponse> responseCodec,
        TStreams streams,
        ClientInterceptorGeneration interceptors,
        ResolvedCallControl control,
        CancellationToken cancellationToken,
        RpcMetricIdentity? metricIdentity, ClientTypedRoute? typed)
        where TStreams : struct, IRpcClientStreamWriter
    {
        var detailMode = control.TelemetryDetailMode;
        var scope = SharpLinkTelemetry.StartClientCall(method, metricIdentity);
        TagLifetimeSource(scope, control.LifetimeSource, detailMode);
        try
        {
            ValueTask<TResponse> invocation;
            if (typed is not null)
                invocation = interceptors.Count == 0
                    ? InvokeTypedUpload(typed, request, requestCodec, responseCodec, streams, control, cancellationToken)
                    : InvokeMixedUpload(typed, request, requestCodec, responseCodec, streams, interceptors, control, cancellationToken);
            else if (interceptors.Count != 0)
            {
                invocation = InvokeClientStreamingInterceptedAsync(
                    method, request, requestCodec, responseCodec, streams, interceptors, control, cancellationToken);
            }
            else
            {
                invocation = InvokeClientStreamingCoreAsync(
                    method, request, requestCodec, responseCodec, streams, control, cancellationToken);
            }
            return ObserveCallAsync(invocation, scope);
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
        return ObserveLogicalStream(method, stream, control.LifetimeSource, detailMode, metricIdentity);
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

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private static async ValueTask<T> ObserveAndReleasePendingTypedUnaryAsync<T>(
        SharpLinkClient? client, ValueTask<T> invocation, SharpLinkTelemetry.CallScope scope)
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
        finally
        {
            // Do not retain the internal receipt, observer scope or Client through an
            // outward result that the caller may read late or abandon.
            invocation = default;
            scope = default;
            var owner = client!;
            client = null;
            owner.ReleaseDirectLogicalInvocation();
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
        => new ObservedStream<T>(method, stream, lifetimeSource, detailMode, metricIdentity, logicalOwner: null);

    private IAsyncEnumerable<T> ObserveLogicalStream<T>(
        RpcMethodDescriptor method,
        IAsyncEnumerable<T> stream,
        ClientCallLifetimeSource lifetimeSource,
        SharpLinkTelemetryDetailMode detailMode,
        RpcMetricIdentity? metricIdentity)
        => new ObservedStream<T>(method, stream, lifetimeSource, detailMode, metricIdentity, this);

    // A logical RPC output stream is single-use. Keep enumeration, metric completion and
    // (for ServerStreaming only) logical ownership in one object. Duplex still releases
    // its logical count in its existing outer iterator, including module cleanup.
    private sealed class ObservedStream<T>(
        RpcMethodDescriptor method,
        IAsyncEnumerable<T> stream,
        ClientCallLifetimeSource lifetimeSource,
        SharpLinkTelemetryDetailMode detailMode,
        RpcMetricIdentity? metricIdentity,
        SharpLinkClient? logicalOwner) : IAsyncEnumerable<T>, IAsyncEnumerator<T>
    {
        private IAsyncEnumerator<T>? _enumerator;
        private SharpLinkTelemetry.CallScope _scope;
        private int _enumerated;
        private int _terminalObserved;
        private int _logicalCompleted;

        public IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _enumerated, 1) != 0)
                throw new InvalidOperationException("A logical RPC stream can only be enumerated once.");
            try
            {
                // As before, start observation at enumeration, not stream construction.
                _scope = SharpLinkTelemetry.StartClientCall(method, metricIdentity);
                TagLifetimeSource(_scope, lifetimeSource, detailMode);
                _enumerator = stream.GetAsyncEnumerator(cancellationToken);
                return this;
            }
            catch (Exception exception)
            {
                Complete(exception);
                throw;
            }
        }

        private IAsyncEnumerator<T> Enumerator => _enumerator ?? throw new InvalidOperationException(
            "The logical RPC stream has not been enumerated.");

        public T Current => Enumerator.Current;

        public ValueTask<bool> MoveNextAsync()
        {
            try
            {
                var move = Enumerator.MoveNextAsync();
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
            try
            {
                if (_enumerator is not null)
                    CompleteAbandoned();
                var dispose = _enumerator?.DisposeAsync() ?? ValueTask.CompletedTask;

                // Preserve the original ServerStreaming boundary: abandonment is recorded
                // before disposal, but logical ownership is released after disposal finishes.
                // Duplex's outer iterator owns that release, so return its original task.
                if (logicalOwner is not null && !dispose.IsCompleted)
                    return AwaitDisposeAsync(dispose);
                ReleaseLogicalCall();
                return dispose;
            }
            catch
            {
                ReleaseLogicalCall();
                throw;
            }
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

        private async ValueTask AwaitDisposeAsync(ValueTask dispose)
        {
            try { await dispose.ConfigureAwait(false); }
            finally { ReleaseLogicalCall(); }
        }

        private void Complete(Exception? exception = null)
        {
            try
            {
                if (Interlocked.Exchange(ref _terminalObserved, 1) == 0)
                    _scope.Complete(exception);
            }
            finally { ReleaseLogicalCall(); }
        }

        private void CompleteAbandoned()
        {
            if (Interlocked.Exchange(ref _terminalObserved, 1) != 0)
                return;

            _scope.CompleteConsumerAbandoned();
            SharpLinkTelemetry.RecordAbandonedCall("client", "consumer_abandoned");
        }

        private void ReleaseLogicalCall()
        {
            if (logicalOwner is not null && Interlocked.Exchange(ref _logicalCompleted, 1) == 0)
                logicalOwner.ReleaseDirectLogicalInvocation();
        }
    }

    private static void TagLifetimeSource(
        SharpLinkTelemetry.CallScope scope,
        ClientCallLifetimeSource lifetimeSource,
        SharpLinkTelemetryDetailMode detailMode)
    {
        if (detailMode != SharpLinkTelemetryDetailMode.Detailed)
            return;

        var value = lifetimeSource.ToTelemetryValue();
        if (value is not null)
            scope.SetTag("rpc.sharplink.lifetime_source", value);
    }
}
