using System.Runtime.CompilerServices;

namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    public SharpLinkInterceptorRegistry TypedInterceptors { get; }

    internal readonly record struct TypedInterceptorSelection(RpcGeneratedUnaryInterceptors? Snapshot)
    {
        internal bool Captured { get; } = true;
    }

    internal ValueTask<TResponse> InvokeUnary<TRequest, TResponse>(RpcMethodDescriptor method,
        in TRequest request, IRpcCodec<TRequest> requestCodec, IRpcCodec<TResponse> responseCodec,
        SharpLinkMetadata? metadata, CancellationToken cancellationToken, PreparedBindingSite prepared,
        in SharpLinkParentDeadline parent = default, RpcMetricIdentity? metricIdentity = null,
        UnaryModuleLifetime? unaryLifetime = null, TypedInterceptorSelection typedSelection = default)
    {
        ArgumentNullException.ThrowIfNull(requestCodec);
        ArgumentNullException.ThrowIfNull(responseCodec);
        cancellationToken.ThrowIfCancellationRequested();
        RequirePreparedRpcShape(method);
        var interceptors = CaptureInterceptorGenerationForInvocation();
        var control = ResolveCallControlForInvocation(
            method, metadata, includeClientDefault: true, interceptors, in parent, metricIdentity, typedSelection) with
        { PreparedSite = prepared };
        var telemetryEnabled = SharpLinkTelemetry.ClientCallsEnabled;
        Interlocked.Increment(ref _activeLogicalInvocations);
        // A bare one-attempt Unary releases its logical count with the pending result.
        // A prepared idempotent call can use that path with its captured disabled generation.
        if (!telemetryEnabled && control.TypedInterceptors is null && interceptors.Count == 0 && _endpointAdmissionPolicy is null &&
            (!method.IsIdempotent ||
             (control.RetryGeneration is { Enabled: false } &&
              !ReferenceEquals(control.SiteForDispatch, PreparedBindingSite.Unprepared))))
            return InvokeUnaryCoreAsync(method, request, requestCodec, responseCodec, control, cancellationToken,
                completeLogicalWithResult: true);
        try
        {
            ValueTask<TResponse> invocation;
            if (telemetryEnabled)
            {
                var launch = StartObservedUnary(method, request, requestCodec, responseCodec, interceptors, control,
                    cancellationToken, metricIdentity, unaryLifetime).GetAwaiter().GetResult();
                return CompleteObservedLogicalInvocation(launch);
            }
            if (interceptors.Count != 0)
            {
                var poolChain = CanPoolUnaryInterceptorChain<TRequest, TResponse>(
                    control.Deadline, _runtimeContext.TimeProvider);
                invocation = InvokeUnaryInterceptedAsync(method, request, requestCodec, responseCodec,
                    interceptors, control, cancellationToken, poolChain, unaryLifetime);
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
            else if (control.TypedInterceptors is not null)
            {
                invocation = InvokeConfiguredUnaryAsync(method, request, requestCodec, responseCodec, control,
                    cancellationToken, unaryLifetime);
                // Consume the private owner frame even if its source won during launch.
                if (CanUseTypedOwner<TRequest, TResponse>(control.Deadline,
                    _runtimeContext.TimeProvider, cancellationToken, unaryLifetime))
                    return invocation.IsCompleted
                        ? AwaitLogicalInvocationAsync(invocation)
                        : AwaitPooledLogicalInvocationAsync(invocation);
            }
            else if (HasEnabledUnaryRetryGeneration(in method, ref control))
                return InvokeDirectUnaryRetryAndCompleteAsync(
                    in method, in request, requestCodec, responseCodec, in control, cancellationToken);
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

    private ValueTask<TResponse> InvokeConfiguredUnaryAsync<TRequest, TResponse>(RpcMethodDescriptor method,
        TRequest request, IRpcCodec<TRequest> requestCodec, IRpcCodec<TResponse> responseCodec,
        ResolvedCallControl control, CancellationToken cancellationToken,
        UnaryModuleLifetime? lifetime, bool deadlineEnforcedOutside = false, RpcMetricIdentity? metricIdentity = null)
    {
        if (control.TypedInterceptors is not { } chain)
            return InvokeUnaryWithOptionalRetryAsync(method, request, requestCodec, responseCodec, control, cancellationToken, metricIdentity);

        var projection = requestCodec as IRpcGeneratedUnaryClientRequest<TRequest>;
        if (projection is null && typeof(TRequest) != typeof(RpcEmptyRequest))
            return ValueTask.FromException<TResponse>(new SharpLinkException(SharpLinkErrorCode.FailedPrecondition,
                "Regenerate the local Client proxy to enable typed Unary interception."));
        if (lifetime is not null && !lifetime.TryRetain())
            return ValueTask.FromException<TResponse>(new SharpLinkException(SharpLinkErrorCode.Unavailable, "RPC module is draining."));

        var clock = _runtimeContext.TimeProvider;
        var context = new SharpLinkUnaryCallContext(method,
            new SharpLinkCallContextValue(null, null, control.Metadata, control.Deadline, clock), cancellationToken);
        var bridgeTimedTerminal = !deadlineEnforcedOutside && control.Deadline.HasValue &&
            method.Kind == RpcMethodKind.Unary && method.HasResponsePayload &&
            CanUseTypedOwner<TRequest, TResponse>(control.Deadline, clock, cancellationToken, lifetime);
        var terminal = new UnaryTerminal<TRequest, TResponse>(
            this, method, requestCodec, responseCodec, control, cancellationToken, bridgeTimedTerminal);
        ValueTask<TResponse> physical;
        try
        {
            physical = projection is not null
                ? projection.InterceptAsync<TResponse, UnaryTerminal<TRequest, TResponse>>(chain, request, context, terminal)
                : chain.InvokeAsync<TRequest, TResponse, UnaryTerminal<TRequest, TResponse>>(request, context, terminal);
        }
        catch
        {
            lifetime?.Release();
            throw;
        }

        if (lifetime is not null)
            physical = CompleteTypedUnaryModuleAsync(physical, lifetime);
        if (!method.ResponseNullable && default(TResponse) is null)
            physical = ValidateTypedUnaryResponseAsync(physical);

        var deadline = deadlineEnforcedOutside ? default : control.Deadline;
        if (!deadline.HasValue && !cancellationToken.CanBeCanceled)
            return physical;
        if (!deadlineEnforcedOutside && CanUseTypedOwner<TRequest, TResponse>(deadline, clock, cancellationToken, lifetime) &&
            !physical.IsCompleted)
            return deadline.HasValue
                ? WaitForDirectTypedUnaryAsync(physical, deadline, control.LogicalCall)
                : WaitForCancellableTypedUnaryAsync(physical, cancellationToken);
        // AsTask consumes the private receipt once. Its physical completion and any module
        // lease are independent of the caller's logical cancellation or timeout.
        return WaitForConfiguredUnaryAsync(physical.AsTask(), deadline, clock, control.LogicalCall, cancellationToken);
    }

    private readonly struct UnaryTerminal<TRequest, TResponse>(SharpLinkClient client, RpcMethodDescriptor method,
        IRpcCodec<TRequest> requestCodec, IRpcCodec<TResponse> responseCodec, ResolvedCallControl control,
        CancellationToken cancellationToken, bool bridgeTimedTerminal) : IRpcGeneratedUnaryTerminal<TRequest, TResponse>
    {
        public ValueTask<TResponse> InvokeAsync(TRequest request)
        {
            var pending = client.InvokeUnaryWithOptionalRetryAsync(
                method, request, requestCodec, responseCodec, control, cancellationToken);
            // Only adapt physical completion. Timed stages still own distinct receipts
            // and retain their existing progress checks and response transformations.
            return bridgeTimedTerminal && !pending.IsCompleted
                ? UnaryTerminalObservation.AwaitPooledTerminalAsync(pending)
                : pending;
        }
    }

    private static async ValueTask<TResponse> ValidateTypedUnaryResponseAsync<TResponse>(ValueTask<TResponse> pending)
        => await pending.ConfigureAwait(false) is { } result ? result :
            throw new SharpLinkException(SharpLinkErrorCode.Internal, "A non-nullable intercepted RPC response was null.");

    private static async ValueTask<TResponse> CompleteTypedUnaryModuleAsync<TResponse>(
        ValueTask<TResponse> physical, UnaryModuleLifetime lifetime)
    {
        try { return await physical.ConfigureAwait(false); }
        finally { lifetime.Release(); }
    }

    // Keep the shared stock independent of collectible closures, large payloads
    // and dynamic module leases. All other shapes retain the existing Task path.
    private static bool CanUseTypedOwner<TRequest, TResponse>(RpcDeadline deadline,
        TimeProvider clock, CancellationToken cancellationToken, UnaryModuleLifetime? lifetime)
        => lifetime is null && ReferenceEquals(clock, TimeProvider.System) &&
            (deadline.HasValue ? !cancellationToken.CanBeCanceled : cancellationToken.CanBeCanceled) &&
            !typeof(TRequest).IsCollectible && !typeof(TResponse).IsCollectible &&
            !RuntimeHelpers.IsReferenceOrContainsReferences<TResponse>() && Unsafe.SizeOf<TResponse>() <= 16;

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private static async ValueTask<TResponse> WaitForDirectTypedUnaryAsync<TResponse>(
        ValueTask<TResponse> physical, RpcDeadline deadline, ClientLogicalCallState? logical)
    {
        using var race = UnaryInterceptorDeadlineRace.Rent(physical, deadline);
        await race.WaitForReadyAsync().ConfigureAwait(false);
        if (race.TryClaim(out var response))
            return response;
        logical?.TryClaimDeadline();
        throw new SharpLinkException(SharpLinkErrorCode.DeadlineExceeded, "Request deadline exceeded.");
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private static async ValueTask<TResponse> WaitForCancellableTypedUnaryAsync<TResponse>(
        ValueTask<TResponse> physical, CancellationToken cancellationToken)
    {
        using var race = UnaryInterceptorDeadlineRace.Rent(physical, default);
        var ready = race.WaitForSourceOrCancellationAsync(cancellationToken, out var registration);
        bool detached;
        try { await ready.ConfigureAwait(false); }
        finally
        {
            // A callback already running may still touch this lease. Never block
            // on its exit and never return that owner to the shared stock.
            detached = registration == default || registration.Unregister();
        }
        if (race.TryClaim(out var response, detached))
            return response;
        return await Task.FromCanceled<TResponse>(cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<TResponse> WaitForConfiguredUnaryAsync<TResponse>(Task<TResponse> physical,
        RpcDeadline deadline, TimeProvider clock, ClientLogicalCallState? logical, CancellationToken cancellationToken)
    {
        try
        {
            if (!deadline.HasValue)
                return await physical.WaitAsync(cancellationToken).ConfigureAwait(false);
            var wait = !cancellationToken.CanBeCanceled && ReferenceEquals(clock, TimeProvider.System) && !physical.IsCompleted
                ? SharpLinkTimer.WaitForUnaryInterceptorDeadlineAsync(physical, deadline, clock)
                : SharpLinkTimer.WaitAsync(physical, deadline, clock, cancellationToken);
            if (await wait.ConfigureAwait(false))
                return await physical.ConfigureAwait(false);
            logical?.TryClaimDeadline();
            throw new SharpLinkException(SharpLinkErrorCode.DeadlineExceeded, "Request deadline exceeded.");
        }
        catch
        {
            // The Task has sole ownership of the original source; observe a late fault even
            // if the user no longer awaits this logical invocation.
            if (!physical.IsCompletedSuccessfully)
                _ = ObserveConfiguredUnaryAsync(physical);
            throw;
        }
    }

    private static async Task ObserveConfiguredUnaryAsync(Task physical)
    {
        try { await physical.ConfigureAwait(false); }
        catch { }
    }
}

internal sealed class UnaryModuleLifetime
{
    private readonly SharpLinkDynamicModuleLease _lease;
    private readonly CancellationTokenSource? _linked;
    private int _references = 1;

    internal SharpLinkClientStreamModuleLeaseOwner? InputOwner { get; }

    internal UnaryModuleLifetime(SharpLinkDynamicModuleLease lease, CancellationTokenSource? linked,
        bool stream = false, SharpLinkDynamicModuleLease producer = default)
    {
        _lease = lease;
        _linked = linked;
        if (stream)
            InputOwner = new SharpLinkClientStreamModuleLeaseOwner(producer, this);
    }

    internal bool TryRetain()
    {
        var count = Volatile.Read(ref _references);
        while (count != 0)
        {
            var observed = Interlocked.CompareExchange(ref _references, count + 1, count);
            if (count == observed)
                return true;
            count = observed;
        }
        return false;
    }

    internal void Release()
    {
        if (Interlocked.Decrement(ref _references) == 0)
        {
            try { InputOwner?.Dispose(); }
            finally
            {
                try { _linked?.Dispose(); }
                finally { _lease.Dispose(); }
            }
        }
    }
}
