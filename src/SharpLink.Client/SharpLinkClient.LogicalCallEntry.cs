namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    // This boundary freezes call control, selects the captured stages and transfers logical completion.
    internal ValueTask<TResponse> InvokeUnary<TRequest, TResponse>(RpcMethodDescriptor method,
        in TRequest request, IRpcCodec<TRequest> requestCodec, IRpcCodec<TResponse> responseCodec,
        SharpLinkMetadata? metadata, CancellationToken cancellationToken, NStudyPreparedSite prepared,
        in SharpLinkCallContextValue parent = default, RpcMetricIdentity? metricIdentity = null,
        ClientProxyRegistration? registration = null, ClientInterceptorGeneration? invocationGeneration = null,
        ClientRpcPhysicalLifetime? physicalLifetime = null)
    {
        ArgumentNullException.ThrowIfNull(requestCodec);
        ArgumentNullException.ThrowIfNull(responseCodec);
        cancellationToken.ThrowIfCancellationRequested();
        RequireNStudyShape(method);
        var interceptors = invocationGeneration ?? CaptureInterceptorGenerationForInvocation();
        var typed = interceptors.FindTypedRoute(registration, method);
        var poolTyped = interceptors.Count == 0 && typed is { CanPool: true } &&
            ReferenceEquals(_runtimeContext.TimeProvider, TimeProvider.System);
        var control = ResolveCallControlForInvocation(
            method, metadata, includeClientDefault: true, interceptors, in parent, metricIdentity,
            allocateTypedLogicalCall: typed is null ? null : !poolTyped) with
        { PreparedSite = prepared, PhysicalLifetime = physicalLifetime };

        var telemetryEnabled = SharpLinkTelemetry.ClientCallsEnabled;
        Interlocked.Increment(ref _activeLogicalInvocations);
        // A bare one-attempt Unary releases its logical count with the pending result.
        // A prepared idempotent call can use that path with its captured disabled generation.
        if (!telemetryEnabled && typed is null && interceptors.Count == 0 && _endpointAdmissionPolicy is null &&
            (!method.IsIdempotent ||
             (control.RetryGeneration is { Enabled: false } &&
              !ReferenceEquals(control.SiteForDispatch, NStudyPreparedSite.Unprepared))))
            return InvokeUnaryCoreAsync(method, request, requestCodec, responseCodec, control, cancellationToken,
                completeLogicalWithResult: true);
        try
        {
            ValueTask<TResponse> invocation;
            if (telemetryEnabled)
            {
                var observed = StartObservedUnary(method, request, requestCodec, responseCodec, interceptors, control,
                    cancellationToken, metricIdentity, typed, poolTyped).GetAwaiter().GetResult();
                return observed.OwnsLogicalRelease ? observed.Result : CompleteLogicalInvocation(observed.Result);
            }
            else if (typed is not null)
            {
                invocation = interceptors.Count == 0
                    ? InvokeTypedUnary(typed, request, requestCodec, responseCodec, control, cancellationToken, poolTyped)
                    : InvokeMixedUnary(typed, request, requestCodec, responseCodec, interceptors, control, cancellationToken);
                if (poolTyped)
                    return invocation.IsCompleted
                        ? AwaitLogicalInvocationAsync(invocation)
                        : AwaitPooledLogicalInvocationAsync(invocation);
            }
            else if (interceptors.Count != 0)
            {
                var poolChain = CanPoolUnaryInterceptorChain<TRequest, TResponse>(
                    control.Deadline, _runtimeContext.TimeProvider);
                invocation = InvokeUnaryInterceptedAsync(method, request, requestCodec, responseCodec,
                    interceptors, control, cancellationToken, poolChain);
                // CompleteLogicalInvocation may return an already-completed
                // invocation directly. Consume the new inner pooled frame
                // here in both cases. Keep the ordinary completed observer
                // for synchronous results/errors; pending public results
                // retain the existing pooled logical observer policy.
                if (poolChain)
                    return invocation.IsCompleted
                        ? AwaitLogicalInvocationAsync(invocation)
                        : AwaitPooledLogicalInvocationAsync(invocation);
            }
            else if (GetEnabledUnaryRetryGeneration(in method, in control) is { } generation)
                return InvokeDirectUnaryRetryAndCompleteAsync(
                    in method, in request, requestCodec, responseCodec, in control, generation, cancellationToken);
            else
                invocation = InvokeUnaryCoreAsync(method, request, requestCodec, responseCodec, control, cancellationToken);
            return CompleteLogicalInvocation(invocation);
        }
        catch
        {
            Interlocked.Decrement(ref _activeLogicalInvocations);
            throw;
        }
    }

    internal ValueTask InvokeOneWay<TRequest, TStreams>(RpcMethodDescriptor method,
        in TRequest request, IRpcCodec<TRequest> requestCodec, in TStreams streams, SharpLinkMetadata? metadata,
        CancellationToken cancellationToken, NStudyPreparedSite prepared, RpcMetricIdentity? metricIdentity = null,
        ClientProxyRegistration? registration = null, ClientInterceptorGeneration? invocationGeneration = null,
        ClientRpcPhysicalLifetime? physicalLifetime = null)
        where TStreams : struct, IRpcClientStreamWriter
    {
        ArgumentNullException.ThrowIfNull(requestCodec);
        cancellationToken.ThrowIfCancellationRequested();
        RequireNStudyShape(method);
        var interceptors = invocationGeneration ?? CaptureInterceptorGenerationForInvocation();
        var typed = interceptors.FindTypedRoute(registration, method);
        var control = ResolveCallControlForInvocation(
            method, metadata, includeClientDefault: false, interceptors, metricIdentity: metricIdentity,
            allocateTypedLogicalCall: typed is null ? null : true) with
        { PreparedSite = prepared, PhysicalLifetime = physicalLifetime };
        Interlocked.Increment(ref _activeLogicalInvocations);
        try
        {
            ValueTask invocation;
            if (SharpLinkTelemetry.ClientCallsEnabled)
                invocation = StartObservedOneWay(method, request, requestCodec, streams, interceptors, control, cancellationToken, metricIdentity, typed)
                    .GetAwaiter().GetResult();
            else if (typed is not null)
                invocation = interceptors.Count == 0
                    ? InvokeTypedOneWay(typed, request, requestCodec, streams, control, cancellationToken)
                    : InvokeMixedOneWay(typed, request, requestCodec, streams, interceptors, control, cancellationToken);
            else if (interceptors.Count != 0)
                invocation = InvokeOneWayInterceptedAsync(method, request, requestCodec, streams, interceptors, control, cancellationToken);
            else
                invocation = InvokeOneWayCoreAsync(method, request, requestCodec, streams, control, cancellationToken);
            return CompleteLogicalInvocation(invocation);
        }
        catch
        {
            Interlocked.Decrement(ref _activeLogicalInvocations);
            throw;
        }
    }

    internal ValueTask<TResponse> InvokeClientStreaming<TRequest, TResponse, TStreams>(RpcMethodDescriptor method,
        in TRequest request, IRpcCodec<TRequest> requestCodec, IRpcCodec<TResponse> responseCodec, in TStreams streams,
        SharpLinkMetadata? metadata, CancellationToken cancellationToken, NStudyPreparedSite prepared,
        SharpLinkClientStreamModuleLeaseOwner? producerLifetime, RpcMetricIdentity? metricIdentity = null,
        ClientProxyRegistration? registration = null, ClientInterceptorGeneration? invocationGeneration = null,
        ClientRpcPhysicalLifetime? physicalLifetime = null)
        where TStreams : struct, IRpcClientStreamWriter
    {
        ArgumentNullException.ThrowIfNull(requestCodec);
        ArgumentNullException.ThrowIfNull(responseCodec);
        cancellationToken.ThrowIfCancellationRequested();
        RequireNStudyShape(method);
        var interceptors = invocationGeneration ?? CaptureInterceptorGenerationForInvocation();
        var typed = interceptors.FindTypedRoute(registration, method);
        var control = ResolveCallControlForInvocation(
            method, metadata, includeClientDefault: false, interceptors, metricIdentity: metricIdentity)
            with
        { PreparedSite = prepared, InputLifetime = producerLifetime, PhysicalLifetime = physicalLifetime };
        Interlocked.Increment(ref _activeLogicalInvocations);
        try
        {
            ValueTask<TResponse> invocation;
            if (SharpLinkTelemetry.ClientCallsEnabled)
                invocation = StartObservedClientStreaming(method, request, requestCodec, responseCodec, streams, interceptors, control, cancellationToken, metricIdentity, typed)
                    .GetAwaiter().GetResult();
            else if (typed is not null)
                invocation = interceptors.Count == 0
                    ? InvokeTypedUpload(typed, request, requestCodec, responseCodec, streams, control, cancellationToken)
                    : InvokeMixedUpload(typed, request, requestCodec, responseCodec, streams, interceptors, control, cancellationToken);
            else if (interceptors.Count != 0)
                invocation = InvokeClientStreamingInterceptedAsync(method, request, requestCodec, responseCodec, streams, interceptors, control, cancellationToken);
            else
            {
                invocation = InvokeClientStreamingCoreAsync(method, request, requestCodec, responseCodec, streams, control, cancellationToken);
                // Consume the pooled source in the logical observer, even if it is already complete.
                return invocation.IsCompleted || typeof(TResponse).IsCollectible
                    ? AwaitLogicalInvocationAsync(invocation)
                    : AwaitPooledLogicalInvocationAsync(invocation);
            }
            return CompleteLogicalInvocation(invocation);
        }
        catch
        {
            Interlocked.Decrement(ref _activeLogicalInvocations);
            throw;
        }
    }

    internal IAsyncEnumerable<TResponse> InvokeServerStreamingResolved<TRequest, TResponse>(
        RpcMethodDescriptor method,
        in TRequest request,
        IRpcCodec<TRequest> requestCodec,
        IRpcCodec<TResponse> responseCodec,
        ClientInterceptorGeneration interceptors,
        ResolvedCallControl control,
        CancellationToken cancellationToken = default, RpcMetricIdentity? metricIdentity = null, ClientTypedRoute? typed = null)
    {
        ArgumentNullException.ThrowIfNull(requestCodec);
        ArgumentNullException.ThrowIfNull(responseCodec);
        ArgumentNullException.ThrowIfNull(interceptors);
        EnsureLogicalCallProgress(control);
        RequireNStudyShape(method);
        Interlocked.Increment(ref _activeLogicalInvocations);
        try
        {
            if (typed is not null)
            {
                var stream = interceptors.Count == 0
                    ? InvokeTypedOutput(typed, request, requestCodec, responseCodec, default(RpcNoClientStreams), control, cancellationToken)
                    : InvokeMixedOutput(typed, request, requestCodec, responseCodec, default(RpcNoClientStreams),
                        interceptors, control, cancellationToken);
                return SharpLinkTelemetry.ClientCallsEnabled
                    ? ObserveLogicalStream(method, stream, control.LifetimeSource, control.TelemetryDetailMode, metricIdentity)
                    : CompleteLogicalInvocation(stream);
            }

            IAsyncEnumerable<TResponse> invocation;
            if (SharpLinkTelemetry.ClientCallsEnabled)
                return InvokeServerStreamingWithTelemetry(method, request, requestCodec, responseCodec, interceptors, control, cancellationToken, metricIdentity);
            if (interceptors.Count != 0)
                invocation = InvokeServerStreamingIntercepted(method, request, requestCodec, responseCodec, interceptors, control, cancellationToken);
            else
                invocation = InvokeServerStreamingCore(method, request, requestCodec, responseCodec, control, cancellationToken);
            return CompleteLogicalInvocation(invocation);
        }
        catch
        {
            Interlocked.Decrement(ref _activeLogicalInvocations);
            throw;
        }
    }

    // The deferred enumerator owns logical-call completion after a successful return.
    internal IAsyncEnumerable<TResponse> BeginDuplexStreamingResolved<TRequest, TResponse, TStreams>(
        RpcMethodDescriptor method,
        in TRequest request,
        IRpcCodec<TRequest> requestCodec,
        IRpcCodec<TResponse> responseCodec,
        in TStreams streams,
        ClientInterceptorGeneration interceptors,
        ResolvedCallControl control,
        CancellationToken cancellationToken = default, RpcMetricIdentity? metricIdentity = null, ClientTypedRoute? typed = null)
        where TStreams : struct, IRpcClientStreamWriter
    {
        ArgumentNullException.ThrowIfNull(requestCodec);
        ArgumentNullException.ThrowIfNull(responseCodec);
        ArgumentNullException.ThrowIfNull(interceptors);
        EnsureLogicalCallProgress(control);
        RequireNStudyShape(method);
        Interlocked.Increment(ref _activeLogicalInvocations);
        try
        {
            if (typed is not null)
            {
                var stream = interceptors.Count == 0
                    ? InvokeTypedOutput(typed, request, requestCodec, responseCodec, streams, control, cancellationToken)
                    : InvokeMixedOutput(typed, request, requestCodec, responseCodec, streams, interceptors, control, cancellationToken);
                return SharpLinkTelemetry.ClientCallsEnabled
                    ? ObserveStream(method, stream, control.LifetimeSource, control.TelemetryDetailMode, metricIdentity)
                    : stream;
            }

            if (SharpLinkTelemetry.ClientCallsEnabled)
                return InvokeDuplexStreamingWithTelemetry(method, request, requestCodec, responseCodec, streams, interceptors, control, cancellationToken, metricIdentity);
            if (interceptors.Count != 0)
                return InvokeDuplexStreamingIntercepted(method, request, requestCodec, responseCodec, streams, interceptors, control, cancellationToken);
            return InvokeDuplexStreamingCore(method, request, requestCodec, responseCodec, streams, control, cancellationToken);
        }
        catch
        {
            Interlocked.Decrement(ref _activeLogicalInvocations);
            throw;
        }
    }
}
