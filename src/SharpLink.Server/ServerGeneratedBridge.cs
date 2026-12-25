using System.Runtime.CompilerServices;

namespace SharpLink.Server;

internal abstract class ServerGeneratedInputOwner
{
    internal ServerGeneratedInputOwner? Next { get; set; }
    internal abstract ValueTask CloseAsync();
}

/// <summary>
/// Binds generated streaming operations to one Server connection. Runtime owns protocol pumping;
/// this invocation-layer bridge owns business exception mapping.
/// </summary>
internal sealed class ServerGeneratedBridge(
    SharpLinkServer server,
    RpcSession session,
    StripedLongMap<ServerCallCancellationState> callCancellations) : IRpcGeneratedServerBridge, IRpcGeneratedUnaryServerBridge
{
    private readonly RpcSessionGeneratedServerBridge _protocolBridge = new(session);

    // Older generated stubs query this property after legacy middleware. Once a
    // chain has existed, these stubs must not skip a captured generation on disable.
    public bool HasUnaryInterceptors => server.TypedInterceptors.EverEnabled;

    public ValueTask<TResponse> InvokeUnary<TRequest, TResponse, TTerminal>(in RpcMethodDescriptor method, TRequest request,
        CancellationToken cancellationToken, in RpcGeneratedEntryDeadline deadline,
        TTerminal terminal)
        where TTerminal : struct, IRpcGeneratedUnaryTerminal<TRequest, TResponse>
    {
        if (deadline.TypedInterceptors is not { } interceptors)
            return terminal.InvokeAsync(request);
        var context = new SharpLinkUnaryCallContext(method, deadline.GetCallContextValue(), cancellationToken);
        return interceptors.InvokeAsync<TRequest, TResponse, TTerminal>(request, context, terminal);
    }

    public void EnsureUserCodeEntry(long requestId, SharpLinkCallContextSnapshot? callContext = null)
    {
        if (callCancellations.TryCapture(
                requestId,
                static (capturedRequestId, state) => state.CaptureLease(capturedRequestId),
                out var callLease) &&
            callLease.TryAcquire())
        {
            try
            {
                // User-code entry and inbound StreamData acceptance are both progress claims:
                // neither may pass after a strong call terminal, and both promote an already-
                // expired monotonic deadline to the terminal reason before returning.
                if (callLease.State.TryAcceptStreamData())
                    return;
                throw ServerCallTerminationMapper.CreateServerCancellationException(
                    callLease.State.Reason,
                    deadlineExceeded: false);
            }
            finally
            {
                callLease.ReleaseUse();
            }
        }

        // Timed non-cooperative calls intentionally may not allocate a call state. They still
        // carry the frozen receiver deadline in the explicitly supplied snapshot.
        if (callContext is { } context &&
            context.DeadlineTimeProvider is { } timeProvider &&
            context.LocalRpcDeadline.IsExpired(timeProvider))
        {
            throw new SharpLinkException(
                SharpLinkErrorCode.DeadlineExceeded,
                "Request deadline exceeded.");
        }
    }

    public IAsyncEnumerable<T> CreateInboundStream<T>(
        long requestId,
        ushort streamId,
        IRpcCodec<T> codec,
        bool payloadNullable,
        CancellationToken cancellationToken, SharpLinkCallContextSnapshot? callContext = null)
    {
        var input = new UserCodeEntryAsyncEnumerable<T>(this, requestId, callContext,
            session.CreateGeneratedInboundStream(requestId, streamId, codec, payloadNullable, cancellationToken));
        if (TryCaptureCall(requestId, out var callLease) && callLease.TryAcquire())
        {
            try { callLease.State.TrackGeneratedInput(input); }
            finally { callLease.ReleaseUse(); }
        }
        return input;
    }

    internal ValueTask FinishGeneratedInputsAsync(long requestId)
    {
        ServerGeneratedInputOwner? inputs = null;
        if (TryCaptureCall(requestId, out var callLease) && callLease.TryAcquire())
        {
            try { inputs = callLease.State.TakeGeneratedInputs(); }
            finally { callLease.ReleaseUse(); }
        }

        if (inputs is null)
            return session.StreamManager.CompleteRequestStreamsAfterDispatchesAsync(requestId, exception: null);

        return FinishTrackedGeneratedInputsAsync(requestId, inputs);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask FinishTrackedGeneratedInputsAsync(long requestId, ServerGeneratedInputOwner? input)
    {
        Exception? failure = null;
        while (input is not null)
        {
            var next = input.Next;
            input.Next = null;
            try { await input.CloseAsync().ConfigureAwait(false); }
            catch (Exception exception)
            {
                failure = failure is null ? exception : new AggregateException(failure, exception);
            }
            input = next;
        }

        await session.StreamManager.CompleteRequestStreamsAfterDispatchesAsync(requestId, failure)
            .ConfigureAwait(false);
        if (failure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private bool TryCaptureCall(long requestId, out ServerCallCancellationLease lease)
        => callCancellations.TryCapture(requestId, static (id, state) => state.CaptureLease(id), out lease);

    private bool HasStaticOutputRegistration(long requestId)
    {
        if (!TryCaptureCall(requestId, out var lease) || !lease.TryAcquire())
            return false;
        try { return !lease.State.HasDynamicExecutionLease; }
        finally { lease.ReleaseUse(); }
    }

    public ValueTask PumpOutboundStreamAsync<T>(
        long requestId,
        ushort streamId,
        IAsyncEnumerable<T> stream,
        IRpcCodec<T> codec,
        RpcMethodDescriptor method,
        CancellationToken cancellationToken, SharpLinkCallContextSnapshot? callContext = null)
        => OutputInvocation<T>.Rent(this, requestId, stream, callContext).PumpAsync(
            streamId, codec, method, cancellationToken);

    private void CompleteFailedOutput(
        long requestId, ushort streamId, RpcMethodDescriptor method, Exception exception, SharpLinkCallContextSnapshot? callContext)
    {
        // A selected call terminal already owns the externally visible outcome. Close
        // only local send flow here; the invocation still owns its physical output join.
        if (GetSelectedTerminal(requestId, callContext) is { } selectedTerminal)
        {
            session.CompleteSendStream(requestId, streamId, selectedTerminal);
            return;
        }

        var protocolError = server.MapStreamServiceException(
            callCancellations, session, requestId, method, exception, callContext);
        session.SendStreamErrorAsync(requestId, streamId, protocolError);
    }

    private SharpLinkException? GetSelectedTerminal(long requestId, SharpLinkCallContextSnapshot? callContext)
    {
        if (callCancellations.TryCapture(
                requestId,
                static (capturedRequestId, state) => state.CaptureLease(capturedRequestId),
                out var callLease) &&
            callLease.TryAcquire())
        {
            try
            {
                var reason = callLease.State.Reason;
                if (reason is not (ServerCallCancellationReason.None or ServerCallCancellationReason.Completed))
                {
                    return ServerCallTerminationMapper.CreateServerCancellationException(
                        reason,
                        deadlineExceeded: reason == ServerCallCancellationReason.DeadlineExceeded);
                }
            }
            finally
            {
                callLease.ReleaseUse();
            }
        }

        if (callContext is { } context &&
            context.DeadlineTimeProvider is { } timeProvider &&
            context.LocalRpcDeadline.IsExpired(timeProvider))
        {
            return new SharpLinkException(
                SharpLinkErrorCode.DeadlineExceeded,
                "Request deadline exceeded.");
        }
        return null;
    }

    private sealed class UserCodeEntryAsyncEnumerable<T>(
        ServerGeneratedBridge bridge, long requestId, SharpLinkCallContextSnapshot? callContext, PooledAsyncStreamDispatcher<T> stream)
        : ServerGeneratedInputOwner, IAsyncEnumerable<T>, IAsyncEnumerator<T>
    {
        private readonly long _lease = stream.CapturePhysicalLeaseGeneration();
        private IAsyncEnumerator<T>? _enumerator;
        internal override ValueTask CloseAsync() => stream.DisposeCapturedLeaseAsync(_lease);

        public IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        {
            bridge.EnsureUserCodeEntry(requestId, callContext);
            var inner = stream.GetAsyncEnumerator(cancellationToken);
            return Interlocked.CompareExchange(ref _enumerator, inner, null) is null
                ? this
                : new UserCodeEntryAsyncEnumerator<T>(bridge, requestId, callContext, inner);
        }

        public T Current => _enumerator!.Current;

        public ValueTask<bool> MoveNextAsync()
        {
            bridge.EnsureUserCodeEntry(requestId, callContext);
            return _enumerator!.MoveNextAsync();
        }

        public ValueTask DisposeAsync() => _enumerator!.DisposeAsync();
    }

    private abstract class OutputInvocationLifetime : IGeneratedOutputPhysicalLifetime
    {
        private object? _streamOrTail;
        protected ServerGeneratedBridge? Bridge { get; private set; }
        protected SharpLinkCallContextSnapshot? CallContext { get; private set; }
        protected long RequestId { get; private set; }
        protected object Source => _streamOrTail!;

        protected void InitializeLifetime(
            ServerGeneratedBridge bridge,
            long requestId,
            object stream,
            SharpLinkCallContextSnapshot? callContext)
        {
            Bridge = bridge;
            RequestId = requestId;
            _streamOrTail = stream;
            CallContext = callContext;
        }

        protected void ResetLifetime()
        {
            Bridge = null;
            RequestId = 0;
            _streamOrTail = null;
            CallContext = null;
        }

        protected virtual void ReleaseToPool()
        {
        }

        public GeneratedOutputPhysicalTail GetPhysicalTail()
        {
            if (_streamOrTail is GeneratedOutputPhysicalTail existing)
                return existing;
            var tail = new GeneratedOutputPhysicalTail();
            _streamOrTail = tail;
            return tail;
        }

        // This observer's state type must not close over a collectible application T.
        // Its one caller consumes the internal ValueTask once after the physical join.
        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
        protected async ValueTask ObservePumpAsync(ValueTask pump, ushort streamId, RpcMethodDescriptor method)
        {
            try
            {
                await pump.ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException)
            {
                Bridge!.CompleteFailedOutput(RequestId, streamId, method, exception, CallContext);
            }
            finally
            {
                // Retain the exact service/module lease, scope and invocation CTS until
                // the original protocol work has physically exited.
                try
                {
                    if (_streamOrTail is GeneratedOutputPhysicalTail tail)
                        await tail.JoinAsync().ConfigureAwait(false);
                }
                finally
                {
                    ReleaseToPool();
                }
            }
        }
    }

    private sealed class OutputInvocation<T>
        : OutputInvocationLifetime, IAsyncEnumerable<T>, IAsyncEnumerator<T>, IGeneratedOutputCreditRegistration
    {
        private const int MaxPoolSize = 16;
        private static readonly bool Poolable = !typeof(T).IsCollectible;
        private static readonly OutputInvocation<T>?[]? Pool = Poolable ? new OutputInvocation<T>?[MaxPoolSize] : null;

        private bool? _staticCreditRegistration;
        private IAsyncEnumerator<T>? _enumerator;

        internal static OutputInvocation<T> Rent(
            ServerGeneratedBridge bridge,
            long requestId,
            IAsyncEnumerable<T> stream,
            SharpLinkCallContextSnapshot? callContext)
        {
            OutputInvocation<T>? instance = null;
            if (Pool is { } pool)
            {
                var start = Environment.CurrentManagedThreadId;
                for (var i = 0; i < pool.Length; i++)
                {
                    ref var slot = ref pool[(start + i) & (MaxPoolSize - 1)];
                    if (Volatile.Read(ref slot) is not null &&
                        Interlocked.Exchange(ref slot, null) is { } cached)
                    {
                        instance = cached;
                        break;
                    }
                }
            }

            instance ??= new OutputInvocation<T>();
            instance.InitializeLifetime(bridge, requestId, stream, callContext);
            return instance;
        }

        protected override void ReleaseToPool()
        {
            _staticCreditRegistration = null;
            _enumerator = null;
            ResetLifetime();
            if (Pool is not { } pool)
                return;

            var start = Environment.CurrentManagedThreadId;
            for (var i = 0; i < pool.Length; i++)
            {
                ref var slot = ref pool[(start + i) & (MaxPoolSize - 1)];
                if (Volatile.Read(ref slot) is null &&
                    Interlocked.CompareExchange(ref slot, this, null) is null)
                {
                    return;
                }
            }
        }

        // One serialized output producer resolves the admitted generation at most once.
        bool IGeneratedOutputCreditRegistration.IsStaticRegistration
            => _staticCreditRegistration ??= Bridge!.HasStaticOutputRegistration(RequestId);

        internal ValueTask PumpAsync(
            ushort streamId, IRpcCodec<T> codec, RpcMethodDescriptor method, CancellationToken cancellationToken)
            => ObservePumpAsync(Bridge!._protocolBridge.PumpOutboundStreamAsync(
                RequestId, streamId, this, codec, method, cancellationToken, CallContext), streamId, method);

        public IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        {
            Bridge!.EnsureUserCodeEntry(RequestId, CallContext);
            _enumerator = ((IAsyncEnumerable<T>)Source).GetAsyncEnumerator(cancellationToken);
            return this;
        }

        public T Current => _enumerator!.Current;

        public ValueTask<bool> MoveNextAsync()
        {
            Bridge!.EnsureUserCodeEntry(RequestId, CallContext);
            return _enumerator!.MoveNextAsync();
        }

        public ValueTask DisposeAsync() => _enumerator!.DisposeAsync();
    }

    private sealed class UserCodeEntryAsyncEnumerator<T>(
        ServerGeneratedBridge bridge, long requestId, SharpLinkCallContextSnapshot? callContext, IAsyncEnumerator<T> enumerator) : IAsyncEnumerator<T>
    {
        public T Current => enumerator.Current;
        public ValueTask<bool> MoveNextAsync()
        {
            bridge.EnsureUserCodeEntry(requestId, callContext);
            return enumerator.MoveNextAsync();
        }
        public ValueTask DisposeAsync() => enumerator.DisposeAsync();
    }
}
