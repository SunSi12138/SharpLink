using System.Runtime.CompilerServices;

namespace SharpLink.Server;

internal sealed partial class SharpLinkServer
{
    internal Action? BeforePeerWorkerInvocationForTests { get; set; }

    // Only direct, uncompressed, static calls can use this handoff. The reader
    // still acquires capacity and the exact binding before processing the next
    // frame. Never resolve a service or enter its executor on either peer reader.
    private PeerDispatch? PreparePeerDispatch(
        ServerConnectionState connection, long requestId, in ServerRequestEnvelope request,
        in PreparedMethodFacts facts, ServerPreparedBindings.Use binding,
        StripedLongMap<ServerCallCancellationState> cancellationMap, CancellationToken loopToken,
        ServerDispatchPermit permit, ServerCallCancellationState? streamState)
    {
        if (ExecutionContext.Capture() is not { } context ||
            !binding.TryEnterExecution(streamState is not null, out var registration, out var lease))
            return null;
        if (lease.IsAcquired)
        {
            lease.Dispose();
            throw new InvalidOperationException("A dynamic registration cannot use static peer dispatch.");
        }

        if (registration.Lifetime != SharpLinkServiceLifetime.Singleton)
            return null;
        // Capture the selected chain on the reader, just as for ordinary
        // dispatch. A replacement between enqueue and execution affects
        // only the next request, including a transition from an empty chain.
        var callContext = CreateCallContext(connection, facts.Descriptor, requestId, request.RpcDeadline,
            request.Metadata, out var interceptors, facts.CanOmitCallContext, facts.UsesCallContextValue);
        // An over-budget call must not consume a cached observer. Reserve
        // first so repeated rejections leave the bounded pool intact.
        var length = request.Arguments.Length;
        if (length != 0 && !ResourceGovernor.TryReserveDecodedBytes(length))
            throw CreateDecodeResourceExhaustion(SharpLinkResourceExhaustion.ServerDecodedBytes,
                "Peer call argument byte budget is exhausted.");

        PeerDispatch work;
        try
        {
            var observer = RentDetachedDispatchObserver();
            work = observer.Peer ??= new PeerDispatch(this, observer);
            if (length != 0)
                work.Payload = CopyAdmissionPayload(request.Arguments);
        }
        catch
        {
            if (length != 0)
                ResourceGovernor.ReleaseDecodedBytes(length);
            throw;
        }

        work.CallContext = callContext;
        work.Interceptors = interceptors;
        work.Context = context;
        work.Invocation = new(connection, requestId, request.RouteId, facts,
            cancellationMap, loopToken, permit, registration, streamState);
        return work;
    }

    private readonly record struct PeerInvocation(
        ServerConnectionState Connection, long RequestId, RpcRouteId RouteId,
        PreparedMethodFacts Facts, StripedLongMap<ServerCallCancellationState> CancellationMap,
        CancellationToken LoopToken, ServerDispatchPermit Permit, ServiceRegistration Registration,
        ServerCallCancellationState? StreamState)
    {
        internal CancellationToken InvokeToken => StreamState?.InvocationToken ?? LoopToken;
    }

    // The detached observer already owns the request scope until the entire
    // dispatch completes. Reuse its bounded cache and its response continuation.
    private sealed class PeerDispatch(SharpLinkServer server, DetachedDispatchObserver observer)
        : PeerStreamDispatchQueue.WorkItem, IDisposable
    {
        private static readonly ContextCallback Run = static state => ((PeerDispatch)state!).Dispatch();
        internal ExecutionContext? Context;
        internal SharpLinkCallContextSnapshot? CallContext;
        internal RpcServerInterceptorSnapshot Interceptors;
        internal PeerInvocation Invocation;
        internal IRpcByteBufferWriter? Payload;
        private ServerPreparedBindings.Use _binding;
        private IDisposable? _scope;

        internal void Queue(ref ServerPreparedBindings.Use binding, ref IDisposable? scope)
        {
            _binding = binding;
            _scope = scope;
            binding = default;
            scope = null;
            try
            {
                // No accesses after publication. A synchronous invocation may
                // finish and return this item to another reader immediately.
                if (Invocation.StreamState is not null && Environment.ProcessorCount >= 4 &&
                    Invocation.Connection.Session.IsPlainTcp)
                {
                    LazyInitializer.EnsureInitialized(ref Invocation.Connection.PeerStreamQueue,
                        static () => new PeerStreamDispatchQueue()).Enqueue(this);
                    return;
                }
                if (ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false))
                    return;
                throw new InvalidOperationException("The peer worker could not be scheduled.");
            }
            catch (Exception error)
            {
                ref readonly var work = ref Invocation;
                try { ReleaseArguments(); }
                catch (Exception cleanup) { error = new AggregateException(error, cleanup); }
                var failed = server.CompleteSyncInvocationFailure(error, work.Connection.Session,
                    work.RequestId, work.StreamState, work.CancellationMap, work.Connection, CallContext, default,
                    work.Facts.Descriptor, work.InvokeToken, work.LoopToken, work.Permit);
                observer.Start(failed, _binding, this);
            }
        }

        public override void Execute() => ExecutionContext.Run(Context!, Run, this);

        private void Dispatch()
        {
            ref readonly var work = ref Invocation;
            ValueTask dispatch;
            try
            {
                // The worker already owns the outer receipt. No secondary
                // detached handoff or second hop through InvokePeerServiceAsync.
                DetachedResponseHandoff handoff = default;
                // Eligibility excludes metadata and deadlines. Never keep a
                // second alias to the borrowed request in the cached item.
                var request = new ServerRequestEnvelope(work.RouteId,
                    Payload is null ? default : new ReadOnlySequence<byte>(Payload.WrittenMemory), default, null);
                dispatch = server.DispatchActivatedRpc(work.Connection, work.RequestId, in request,
                    default, work.Facts, _binding, work.CancellationMap, work.LoopToken, work.StreamState, work.Permit,
                    work.InvokeToken, work.StreamState is not null, work.StreamState is null, ref handoff, this);
            }
            catch (Exception error)
            {
                dispatch = error is SharpLinkException { Code: SharpLinkErrorCode.ProtocolViolation }
                    ? work.Connection.CloseAsync() : ValueTask.FromException(error);
            }
            observer.Start(dispatch, _binding, this);
        }

        internal SharpLinkCallContextSnapshot? GetContext(out RpcServerInterceptorSnapshot interceptors)
        {
            server.BeforePeerWorkerInvocationForTests?.Invoke();
            interceptors = Interceptors;
            return CallContext;
        }

        // The decoder and the handler can retain the arguments until the
        // invocation is consumed. Sending the response must never retain the
        // decoded-byte reservation, even when the physical pump is saturated.
        internal ValueTask FinishInvocation(ValueTask invocation)
        {
            if (Payload is null)
                return invocation;
            if (!invocation.IsCompleted)
                return AwaitInvocationAsync(invocation);
            try { invocation.GetAwaiter().GetResult(); }
            finally { ReleaseArguments(); }
            return default;
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
        private async ValueTask AwaitInvocationAsync(ValueTask invocation)
        {
            try { await invocation.ConfigureAwait(false); }
            finally { ReleaseArguments(); }
        }

        internal void ReleaseArguments()
        {
            if (Payload is not { } payload)
                return;
            Payload = null;
            var length = payload.WrittenCount;
            try { server._runtimeContext.Buffers.Return(payload); }
            finally { server.ResourceGovernor.ReleaseDecodedBytes(length); }
        }

        public void Dispose()
        {
            // Setup failures can skip invocation altogether.
            try { ReleaseArguments(); }
            finally
            {
                var scope = _scope;
                Invocation = default;
                Context = null;
                CallContext = null;
                Interceptors = default;
                _binding = default;
                _scope = null;
                scope?.Dispose();
            }
        }
    }
}
