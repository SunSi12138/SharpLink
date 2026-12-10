using System.Runtime.CompilerServices;

namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    internal class TypedClientInvocation<TRequest, TResponse, TTerminal>(ClientTypedRoute<TRequest, TResponse> route)
        : SharpLinkTypedInterceptorLease<TRequest, TResponse>, ISharpLinkTypedClientOptionsOwner
        where TTerminal : struct, IClientTypedTerminal<TRequest, TResponse>
    {
        [Flags]
        private enum StageState : byte
        {
            Closed = 0,
            Ready = 1,
            NextTaken = 2,
            Launching = 4,
            HasForwardingCandidate = 8,
            Forwarded = 16
        }

        private struct Stage
        {
            public StageState State;
            public TRequest Request;
        }

        private readonly Lock _gate = new();
        private readonly Stage[] _stages = new Stage[route.Count + 1];
        private long _version;
        private int _active;
        private bool _poolFrames;
        private bool _finished;
        private bool _abandoned;
        private bool _allowForwarding;
        private ValueTask<TResponse>[]? _forwardingCandidates;
        private SharpLinkClient? _client;
        private TTerminal _terminal;
        private ResolvedCallControl _control;
        private CancellationToken _cancellationToken;
        private SharpLinkMetadata? _metadata;

        protected RpcMethodKind MethodKind => route.Method.Kind;
        protected TimeProvider Clock => _client!._runtimeContext.TimeProvider;
        protected RpcDeadline Deadline => _control.Deadline;
        protected ClientLogicalCallState? LogicalCall => _control.LogicalCall;

        internal void Initialize(SharpLinkClient client, TRequest request,
            TTerminal terminal, ResolvedCallControl control,
            CancellationToken cancellationToken, bool poolFrames)
        {
            if (control.ModuleLifetime?.TryRetain() == false)
                throw SharpLinkModuleRpcChannel.Draining();
            lock (_gate)
            {
                _version++;
                _active = 1;
                _finished = false;
                _abandoned = false;
                _client = client;
                _terminal = terminal;
                _control = control;
                _cancellationToken = cancellationToken;
                _metadata = control.Metadata;
                _poolFrames = poolFrames;
                _allowForwarding = poolFrames && control.Deadline.HasValue;
                _stages[0] = new Stage { State = StageState.Ready, Request = request };
            }
        }

        internal override SharpLinkTypedCallFacts ReadFacts(long version, int node)
        {
            lock (_gate)
            {
                EnsureLive(version, node);
                // Expose outgoing metadata and deadline, not a parent or server identity.
                var context = new SharpLinkCallContextValue(null, null, _metadata, Deadline, Clock);
                return new SharpLinkTypedCallFacts(route.Method, context, _cancellationToken);
            }
        }

        internal override TRequest ReadRequest(long version, int node)
        {
            lock (_gate)
            {
                EnsureLive(version, node);
                return _stages[node].Request;
            }
        }

        void ISharpLinkTypedClientOptionsOwner.SetMetadata(long generation, int stage, SharpLinkMetadata? metadata)
        {
            lock (_gate)
            {
                EnsureLive(generation, stage);
                if ((_stages[stage].State & StageState.Ready) == 0)
                    throw new InvalidOperationException("Outgoing metadata can only be set before calling next.");
                if (metadata is { Count: > 0 } &&
                    ProtocolV2PayloadCodec.GetMetadataPayloadLength(metadata) > _client!._protocolOptions.MaxMetadataBytes)
                    throw new ArgumentOutOfRangeException(nameof(metadata), "Metadata exceeds the client size limit.");
                _metadata = metadata;
            }
        }

        private void EnsureLive(long version, int node)
        {
            if (version != _version || _stages[node].State == StageState.Closed)
                throw new InvalidOperationException("This typed interceptor stage has completed.");
        }

        internal override ValueTask<TResponse> InvokeNext(long version, int node, bool replace, TRequest request)
        {
            var child = node + 1;
            var terminal = child == route.Count;
            bool launchingChild;
            bool rememberDownstream;
            lock (_gate)
            {
                EnsureLive(version, node);
                var state = _stages[node].State;
                if ((state & StageState.Ready) == 0)
                    throw new InvalidOperationException("Invoke typed interceptor next at most once per stage.");

                rememberDownstream = (state & StageState.Launching) != 0;
                launchingChild = _allowForwarding && !terminal;
                _stages[node].State = (state & StageState.Launching) | StageState.NextTaken;
                _stages[child] = new Stage
                {
                    State = StageState.Ready | (launchingChild ? StageState.Launching : StageState.Closed),
                    Request = replace ? request : _stages[node].Request
                };
                _active++;
            }

            ValueTask<TResponse> invocation = default;
            if (!terminal)
            {
                // Enter the stage in its caller's existing synchronous scope.
                try { invocation = StartNode(child, terminal: false); }
                catch (Exception exception)
                {
                    CloseNode(child);
                    return ValueTask.FromException<TResponse>(exception);
                }
            }

            var downstream = launchingChild && TryForward(child, invocation)
                ? invocation
                : !_poolFrames ? InvokeChildAsync(child, terminal, invocation)
                : terminal ? InvokePooledTerminalAsync(child)
                : ObservePooledInterceptor(child, invocation);
            if (rememberDownstream && !downstream.IsCompleted)
                RememberForwardingCandidate(version, node, downstream);
            return downstream;
        }

        private void RememberForwardingCandidate(long version, int node, ValueTask<TResponse> downstream)
        {
            lock (_gate)
            {
                // An async callback can leave its synchronous launch before its next returns.
                if (version != _version || (_stages[node].State & StageState.Launching) == 0 ||
                    _stages[node + 1].State == StageState.Closed)
                    return;
                (_forwardingCandidates ??= new ValueTask<TResponse>[route.Count])[node] = downstream;
                _stages[node].State |= StageState.HasForwardingCandidate;
            }
        }

        private bool TryForward(int node, ValueTask<TResponse> invocation)
        {
            lock (_gate)
            {
                var state = _stages[node].State;
                _stages[node].State = state & ~(StageState.Launching | StageState.HasForwardingCandidate);
                if ((state & StageState.HasForwardingCandidate) == 0)
                    return false;
                var downstream = _forwardingCandidates![node];
                _forwardingCandidates[node] = default;
                // A tracked downstream had a source; equality compares its identity and token,
                // never the result. The child is the only owner of the attached stage's close.
                if (_stages[node + 1].State == StageState.Closed || !invocation.Equals(downstream))
                    return false;
                _stages[node].State |= StageState.Forwarded;
                return true;
            }
        }


        private async ValueTask<TResponse> InvokeChildAsync(int node, bool terminal, ValueTask<TResponse> stage)
        {
            try { return await (terminal ? StartNode(node, terminal: true) : stage).ConfigureAwait(false); }
            finally { CloseNode(node); }
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        private async ValueTask<TResponse> InvokePooledTerminalAsync(int node)
        {
            try { return await StartNode(node, terminal: true).ConfigureAwait(false); }
            finally { CloseNode(node); }
        }

        private readonly struct SharedObserverPool { }
        private readonly struct UntimedOuterObserverPool { }

        private ValueTask<TResponse> ObservePooledInterceptor(int node, ValueTask<TResponse> invocation)
            // Two pending nested observers otherwise compete for the same builder cache.
            // Give the outer observer of a deep untimed chain a distinct state-machine type.
            => node == 1 && route.Count > 2 && !Deadline.HasValue
                ? ObservePooledInterceptorAsync<UntimedOuterObserverPool>(node, invocation)
                : ObservePooledInterceptorAsync<SharedObserverPool>(node, invocation);

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        private async ValueTask<TResponse> ObservePooledInterceptorAsync<TPool>(int node, ValueTask<TResponse> invocation)
            where TPool : struct
        {
            try { return await invocation.ConfigureAwait(false); }
            finally { CloseNode(node); }
        }

        private ValueTask<TResponse> StartNode(int node, bool terminal)
        {
            if (LogicalCall is { } logicalCall && !logicalCall.TryEnterProgress(Deadline, Clock))
                throw CreateDeadlineExceededException();

            if (!terminal)
                return route.InvokeNode(this, _version, node);

            SharpLinkMetadata? metadata;
            lock (_gate)
                metadata = _metadata;
            var terminalControl = _control with { Metadata = metadata is { Count: > 0 } ? metadata : null };
            return _terminal.Invoke(_client!, route.Method, _stages[node].Request, terminalControl, _cancellationToken);
        }

        protected ValueTask<TResponse> InvokeEntry() => StartNode(0, terminal: false);

        protected TResponse RecordResult(TResponse result)
        {
            if (Volatile.Read(ref _abandoned))
                throw new InvalidOperationException("An interceptor returned before its typed next completed.");
            if (result is null &&
                (route.Method.Kind is RpcMethodKind.ServerStreaming or RpcMethodKind.DuplexStreaming ||
                 !route.Method.ResponseNullable))
                throw new InvalidCastException("A non-nullable intercepted RPC response was null.");
            return result;
        }

        internal async ValueTask<TResponse> RunAsync()
        {
            var succeeded = false;
            try
            {
                // An async entry restores the caller's ExecutionContext when
                // middleware changes ambient values in its synchronous prefix.
                TResponse response;
                try { response = await InvokeEntry().ConfigureAwait(false); }
                finally { CloseRoot(); }
                var result = RecordResult(response);
                succeeded = true;
                return result;
            }
            finally { Finish(succeeded, timed: false); }
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        internal async ValueTask<TResponse> RunPooledUntimedAsync()
        {
            var succeeded = false;
            try
            {
                // An async entry restores the caller's ExecutionContext when
                // middleware changes ambient values in its synchronous prefix.
                TResponse response;
                try { response = await InvokeEntry().ConfigureAwait(false); }
                finally { CloseRoot(); }
                var result = RecordResult(response);
                succeeded = true;
                return result;
            }
            finally { Finish(succeeded, timed: false); }
        }

        protected void CloseRoot() => CloseNode(0);

        private void CloseNode(int node)
        {
            ClientRpcPhysicalLifetime? lifetime = null;
            lock (_gate)
            {
                while (true)
                {
                    var state = _stages[node].State;
                    if (state == StageState.Closed)
                        throw new InvalidOperationException("The typed interceptor stage was already closed.");
                    if ((state & StageState.NextTaken) != 0 && _stages[node + 1].State != StageState.Closed)
                        Volatile.Write(ref _abandoned, true);
                    if ((state & StageState.HasForwardingCandidate) != 0)
                        _forwardingCandidates![node] = default;
                    _stages[node] = default;
                    _active--;
                    if (node == 0 || (_stages[node - 1].State & StageState.Forwarded) == 0)
                        break;
                    node--;
                }

                if (_active == 0 && _finished)
                    lifetime = ClearInvocation();
            }
            lifetime?.Dispose();
        }

        protected void Finish(bool succeeded, bool timed)
        {
            ClientRpcPhysicalLifetime? lifetime;
            bool returnToPool;
            lock (_gate)
            {
                _finished = true;
                // A deadline or a stage abandoning an already-started next leaves physical
                // work alive. Its last stage clears references; that rental is not retained.
                if (_active != 0)
                    return;

                lifetime = ClearInvocation();
                returnToPool = succeeded && _poolFrames && _version != long.MaxValue;
            }
            lifetime?.Dispose();
            if (returnToPool)
                route.Return(this, timed);
            // No owner access after successful publication.
        }

        private ClientRpcPhysicalLifetime? ClearInvocation()
        {
            var lifetime = _control.ModuleLifetime;
            _client = null;
            _terminal = default;
            _control = default;
            _cancellationToken = default;
            _metadata = null;
            return lifetime;
        }
    }
}
