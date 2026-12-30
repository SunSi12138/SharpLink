using System.Runtime.CompilerServices;

namespace SharpLink.Server;

internal sealed partial class SharpLinkServer
{
    private const int DetachedDispatchObserverSlots = 16;
    private DetachedDispatchObserver?[]? _detachedDispatchObservers;

    private struct DispatchRequestLaunch(
        SharpLinkServer server,
        ServerConnectionState connection,
        long requestId,
        ProtocolV2FrameFlags flags,
        ReadOnlySequence<byte> payload,
        StripedLongMap<ServerCallCancellationState> requestCancellationMap,
        CancellationToken serverLoopToken,
        int oneWayInputCount,
        bool detachResponse) : IAsyncStateMachine
    {
        internal Task Result = Task.CompletedTask;

        public void MoveNext()
        {
            try
            {
                Result = server.DispatchRequestCore(
                    connection, requestId, flags, payload,
                    requestCancellationMap, serverLoopToken, oneWayInputCount, detachResponse);
            }
            catch (Exception exception)
            {
                // Scope creation and disposal can throw outside the dispatch catch.
                // Preserve the async entry boundary for both kinds of callers.
                if (!detachResponse)
                {
                    var builder = AsyncTaskMethodBuilder.Create();
                    builder.SetException(exception);
                    Result = builder.Task;
                    return;
                }
                try { LogRpcDispatchUnhandledException(server._logger, exception); }
                catch (Exception) { } // A broken logger cannot stop the read loop.
            }
        }

        public void SetStateMachine(IAsyncStateMachine stateMachine)
            => throw new InvalidOperationException();
    }

    private Task HandOffPendingDispatch(
        ValueTask dispatchTask,
        bool detachResponse,
        ref ServerPreparedBindings.Use bindingUse,
        ref IDisposable? requestScope)
    {
        if (detachResponse)
        {
            var observer = RentDetachedDispatchObserver();
            var movedBinding = bindingUse;
            var movedScope = requestScope;
            bindingUse = default;
            requestScope = null;
            observer.Start(dispatchTask, movedBinding, movedScope);
            return Task.CompletedTask;
        }
        var awaitedBinding = bindingUse;
        var awaitedScope = requestScope;
        bindingUse = default;
        requestScope = null;
        return FinishDispatchRequestAsync(dispatchTask, awaitedBinding, awaitedScope);
    }

    private async Task FinishDispatchRequestAsync(
        ValueTask dispatchTask,
        ServerPreparedBindings.Use bindingUse,
        IDisposable? requestScope)
    {
        try
        {
            await dispatchTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (SharpLinkException exception) when (
            exception.Code == SharpLinkErrorCode.ConnectionClosed)
        {
        }
        catch (Exception ex)
        {
            LogRpcDispatchUnhandledException(_logger, ex);
        }
        finally
        {
            try { bindingUse.Dispose(); }
            finally { requestScope?.Dispose(); }
        }
    }

    private DetachedDispatchObserver RentDetachedDispatchObserver()
    {
        var cache = Volatile.Read(ref _detachedDispatchObservers);
        if (cache is null)
        {
            var slots = new DetachedDispatchObserver?[DetachedDispatchObserverSlots];
            cache = Interlocked.CompareExchange(ref _detachedDispatchObservers, slots, null) ?? slots;
        }

        int first = Environment.CurrentManagedThreadId;
        for (var i = 0; i < cache.Length; i++)
        {
            ref var slot = ref cache[(first + i) & (DetachedDispatchObserverSlots - 1)];
            if (Volatile.Read(ref slot) is not null &&
                Interlocked.Exchange(ref slot, null) is { } observer)
                return observer;
        }
        return new DetachedDispatchObserver(this, cache);
    }

    private sealed class DetachedDispatchObserver
    {
        private readonly SharpLinkServer _server;
        private readonly DetachedDispatchObserver?[] _cache;
        private readonly Action _resume;
        private ValueTask _dispatch;
        internal PeerDispatch? Peer;
        private ServerPreparedBindings.Use _binding;
        private IDisposable? _scope;

        internal DetachedDispatchObserver(SharpLinkServer server, DetachedDispatchObserver?[] cache)
        {
            _server = server;
            _cache = cache;
            _resume = Complete;
        }

        internal void Start(
            ValueTask dispatch,
            ServerPreparedBindings.Use binding,
            IDisposable? scope)
        {
            _dispatch = dispatch;
            _binding = binding;
            _scope = scope;
            if (dispatch.IsCompleted)
            {
                Complete();
                return;
            }

            try
            {
                // Flow request ExecutionContext without capturing a transport scheduler.
                // A racing callback can consume the source and return this observer; do not touch it afterwards.
                dispatch.ConfigureAwait(false).GetAwaiter().OnCompleted(_resume);
            }
            catch (Exception exception)
            {
                _dispatch = default;
                _binding = default;
                _scope = null;
                _server.CompleteDetachedResponse(ValueTask.FromException(exception), binding, scope);
            }
        }

        private void Complete()
        {
            var dispatch = _dispatch;
            var binding = _binding;
            var scope = _scope;
            _dispatch = default;
            _binding = default;
            _scope = null;
            _server.CompleteDetachedResponse(dispatch, binding, scope);
            if (_server.CurrentState != ServerState.Running)
                return;

            int first = Environment.CurrentManagedThreadId;
            for (var i = 0; i < _cache.Length; i++)
            {
                ref var slot = ref _cache[(first + i) & (DetachedDispatchObserverSlots - 1)];
                if (Volatile.Read(ref slot) is null &&
                    Interlocked.CompareExchange(ref slot, this, null) is null)
                    return;
            }
        }
    }
}
