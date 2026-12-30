namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    internal RpcGeneratedUnaryInterceptors? CaptureTypedInterceptors(in RpcMethodDescriptor method)
        => TypedInterceptors.Capture() is { } snapshot && snapshot.AppliesTo(in method) ? snapshot : null;

    internal ResolvedCallControl ResolveCallControlForInvocation(
        RpcMethodDescriptor method,
        SharpLinkMetadata? metadata,
        bool includeClientDefault,
        in SharpLinkParentDeadline parent = default, RpcMetricIdentity? metricIdentity = null,
        TypedInterceptorSelection typedSelection = default)
    {
        var interceptors = typedSelection.Captured ? typedSelection.Snapshot : CaptureTypedInterceptors(in method);
        var lifetimeSource = ClientCallLifetimeSource.None;
        try
        {
            var control = ResolveCallControl(
                metadata,
                includeClientDefault,
                method.HasMethodTimeout,
                method.MethodTimeout,
                ref lifetimeSource,
                allocateSharedLogicalCall: MayObserveSharedLogicalCallAcrossParticipants(method, interceptors),
                parent: in parent);
            control = CaptureRetryGenerationForInvocation(method, control) with { TypedInterceptors = interceptors };
            // A response transform only runs after the retry loop succeeds. It cannot
            // detach a live attempt. The waiter and retries check the same system
            // deadline. Custom clocks, admission and streams already have shared state.
            if (control.LogicalCall is null && control.HasTimedInterceptedRetry &&
                !(method.HasResponsePayload && interceptors is { HasSingleResponseTransform: true }))
                return control with { LogicalCall = new ClientLogicalCallState() };
            return control;
        }
        catch (SharpLinkException exception)
        {
            if (SharpLinkTelemetry.ClientCallsEnabled)
            {
                var detailMode = CaptureTelemetryDetailGeneration().Mode;
                var scope = SharpLinkTelemetry.StartClientCall(method, metricIdentity, TelemetryTransportRole);
                TagLifetimeSource(scope, lifetimeSource, detailMode);
                scope.Complete(exception);
            }
            throw;
        }
    }

    // The logical-call object only publishes observable state when more than one participant can
    // observe the deadline claim: a streaming dispatcher, a client-stream producer, or a client
    // interceptor. Plain unary and plain oneway invocations are single-participant, so their
    // deadline is re-checked directly from the frozen control instead of allocating an object per
    // call. The interceptor generation must be the one captured by the calling entry point: an
    // interceptor published after that capture belongs to the next logical call, and re-reading
    // the live generation here could select an intercepted pipeline with no shared state.
    private bool MayObserveSharedLogicalCallAcrossParticipants(
        RpcMethodDescriptor method,
        RpcGeneratedUnaryInterceptors? interceptors)
        => method.Kind is RpcMethodKind.ClientStreaming
            or RpcMethodKind.ServerStreaming
            or RpcMethodKind.DuplexStreaming
           || method.HasClientStreams
           // The generated scalar pipeline checks the same monotonic system deadline at
           // each stage. A custom clock may jump between the wait and the next dispatch.
           || (interceptors is not null &&
               (_endpointAdmissionPolicy is not null || !ReferenceEquals(_runtimeContext.TimeProvider, TimeProvider.System)));
}
