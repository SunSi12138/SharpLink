using System.Threading.Tasks.Sources;

namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    internal ValueTask<TResponse> InvokeUnary<TRequest, TResponse>(RpcMethodDescriptor method,
        in TRequest request, IRpcCodec<TRequest> requestCodec, IRpcCodec<TResponse> responseCodec,
        SharpLinkMetadata? metadata, CancellationToken cancellationToken, NStudyPreparedSite prepared,
        in SharpLinkCallContextValue parent = default, RpcMetricIdentity? metricIdentity = null)
    {
        ArgumentNullException.ThrowIfNull(requestCodec);
        ArgumentNullException.ThrowIfNull(responseCodec);
        cancellationToken.ThrowIfCancellationRequested();
        RequireNStudyShape(method);
        var interceptors = CaptureInterceptorGenerationForInvocation();
        var control = ResolveCallControlForInvocation(
            method, metadata, includeClientDefault: true, interceptors, in parent, metricIdentity) with
        { PreparedSite = prepared };
        var telemetryEnabled = SharpLinkTelemetry.ClientCallsEnabled;
        var activeInvocations = Interlocked.Increment(ref _activeLogicalInvocations);
        // A bare one-attempt Unary releases its logical count with the pending result.
        // A prepared idempotent call can use that path with its captured disabled generation.
        if (!telemetryEnabled && interceptors.Count == 0 && _endpointAdmissionPolicy is null &&
            (!method.IsIdempotent ||
             (control.RetryGeneration is { Enabled: false } &&
              !ReferenceEquals(control.SiteForDispatch, NStudyPreparedSite.Unprepared))))
            return InvokeUnaryCoreAsync(method, request, requestCodec, responseCodec, control, cancellationToken,
                UnaryCompletionOwner.PhysicalResult);
        try
        {
            ValueTask<TResponse> invocation;
            if (telemetryEnabled)
                invocation = StartObservedUnary(method, request, requestCodec, responseCodec, interceptors, control, cancellationToken, metricIdentity)
                    .GetAwaiter().GetResult();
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
            {
                if (activeInvocations > 1 && !typeof(TResponse).IsCollectible)
                    return InvokeUnaryCoreAsync(method, request, requestCodec, responseCodec, control, cancellationToken,
                        UnaryCompletionOwner.QueuedObserver);
                invocation = InvokeUnaryCoreAsync(method, request, requestCodec, responseCodec, control, cancellationToken);
            }
            return CompleteLogicalInvocation(invocation);
        }
        catch
        {
            Interlocked.Decrement(ref _activeLogicalInvocations);
            throw;
        }
    }

    private enum UnaryCompletionOwner : byte
    {
        Caller,
        PhysicalResult,
        QueuedObserver,
    }

    private ValueTask<T> CompleteQueuedUnaryInvocation<T>(ValueTask<T> invocation, RpcRequestOperation<T> operation)
        => invocation.IsCompleted
            ? CompleteLogicalInvocation(invocation)
            : ConcurrentUnaryLogicalCompletion<T>.Observe(this, operation);

    /// <summary>
    /// Observes a single pending attempt independently of the caller, as the stock async wrapper
    /// does. Share a small result-source pool across workers so a burst can reuse more than the
    /// runtime builder's per-thread and per-core caches can supply. Physical results still retire in the observer.
    /// </summary>
    private sealed class ConcurrentUnaryLogicalCompletion<T> : IValueTaskSource<T>, IThreadPoolWorkItem
    {
        private const int MaxRetained = 32;
        private static readonly ConcurrentQueue<ConcurrentUnaryLogicalCompletion<T>> s_pool = new();
        private static readonly ContextCallback s_publish = static state => ((ConcurrentUnaryLogicalCompletion<T>)state!).Publish();
        private static int s_retained;
        private ManualResetValueTaskSourceCore<T> _result;
        private RpcRequestOperation<T>? _physical;
        private short _physicalVersion;
        private SharpLinkClient? _owner;
        private ExecutionContext? _context;
        private int _users;

        internal static ValueTask<T> Observe(SharpLinkClient owner, RpcRequestOperation<T> operation)
        {
            if (s_pool.TryDequeue(out var source))
                Interlocked.Decrement(ref s_retained);
            else
                source = new ConcurrentUnaryLogicalCompletion<T>();

            // Both the physical publisher and the public consumer must leave before Reset.
            source._users = 2;
            source._owner = owner;
            source._context = ExecutionContext.Capture();
            source._physical = operation;
            source._physicalVersion = operation.ResultVersion;
            var result = new ValueTask<T>(source, source._result.Version);
            operation.RegisterQueuedLogicalObserver(source._physicalVersion, source);
            return result;
        }

        void IThreadPoolWorkItem.Execute()
        {
            // Restore the issuer's context on the completion worker, as the async builder does.
            var context = _context;
            _context = null;
            if (context is null)
                Publish();
            else
                ExecutionContext.Run(context, s_publish, this);
        }

        private void Publish()
        {
            var physical = _physical!;
            var physicalVersion = _physicalVersion;
            var owner = _owner!;
            _physical = null;
            _owner = null;
            try
            {
                T value;
                try
                {
                    value = physical.ConsumeQueuedLogicalObserverResult(physicalVersion);
                }
                catch (Exception exception)
                {
                    owner.ReleaseDirectLogicalInvocation();
                    _result.SetException(exception);
                    return;
                }

                owner.ReleaseDirectLogicalInvocation();
                _result.SetResult(value);
            }
            finally
            {
                Release();
            }
        }

        ValueTaskSourceStatus IValueTaskSource<T>.GetStatus(short version) => _result.GetStatus(version);

        void IValueTaskSource<T>.OnCompleted(Action<object?> continuation, object? state, short version,
            ValueTaskSourceOnCompletedFlags flags) => _result.OnCompleted(continuation, state, version, flags);

        T IValueTaskSource<T>.GetResult(short version)
        {
            // An early or stale consumer cannot return the current lease to the pool.
            if (_result.GetStatus(version) == ValueTaskSourceStatus.Pending)
                throw new InvalidOperationException("The logical RPC result has not completed.");

            try
            {
                return _result.GetResult(version);
            }
            finally
            {
                Release();
            }
        }

        private void Release()
        {
            if (Interlocked.Decrement(ref _users) != 0)
                return;

            _result.Reset();
            if (Interlocked.Increment(ref s_retained) <= MaxRetained)
                s_pool.Enqueue(this);
            else
                Interlocked.Decrement(ref s_retained);
        }
    }
}
