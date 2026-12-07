namespace SharpLink.Server;

internal sealed partial class ServerCallCancellationState
{
    private static readonly ContextCallback ResumeReadyContext = static state =>
        ((ServerCallCancellationState)state!).ResumeReadyInvocation();
    private static readonly ContextCallback ObserveReadyResponseContext = static state =>
        ((ServerCallCancellationState)state!).ObserveDetachedCompletion();
    private static readonly ContextCallback ObserveReadyScopeContext = static state =>
        ((ServerCallCancellationState)state!).ObserveReadyScope();

    private Action? _readyInvocationContinuation;
    private ExecutionContext? _readyExecutionContext;
    private ExecutionContext? _readyDetachedExecutionContext;
    private SharpLinkCallContextSnapshot? _readyCallContext;
    private DeferredCallServiceScope _readyServiceScope;
    private IServiceScope? _readyOwnedDisposalScope;
    private ServerConnectionState? _readyConnection;
    private StripedLongMap<ServerCallCancellationState>? _readyCancellationMap;
    private IRpcByteBufferWriter? _readyWriter;
    private PacketToken _readyPacket;
    private ServerDispatchPermit _readyPermit;
    private SharpLinkMetadata? _readyMetadata;
    private RpcMethodDescriptor _readyMethod;
    private CancellationToken _readyInvokeToken;

    // Only the original request owner can prepare and launch this handoff. The
    // handler source is still unconsumed, and no request payload is retained.
    internal void PrepareReadyInvocation(
        ValueTask invocation, ServerConnectionState connection,
        StripedLongMap<ServerCallCancellationState> cancellationMap,
        IRpcByteBufferWriter writer, PacketToken packet, ServerDispatchPermit permit,
        SharpLinkMetadata? metadata, RpcMethodDescriptor method, CancellationToken invokeToken,
        ExecutionContext executionContext, SharpLinkCallContextSnapshot? callContext)
    {
        _detachedResponse = invocation;
        _readyExecutionContext = executionContext;
        _readyCallContext = callContext;
        _readyConnection = connection;
        _readyCancellationMap = cancellationMap;
        _readyWriter = writer;
        _readyPacket = packet;
        _readyPermit = permit;
        _readyMetadata = metadata;
        _readyMethod = method;
        _readyInvokeToken = invokeToken;
    }

    internal bool HasReadyInvocationForDiagnostics => _readyConnection is not null;
    internal bool HasReadyServiceScopeForDiagnostics
        => _readyServiceScope.Context is not null && _readyOwnedDisposalScope is null;
    internal bool HasReadyOwnedDisposalForDiagnostics => _readyOwnedDisposalScope is not null;

    internal void AttachReadyServiceScope(in DeferredCallServiceScope deferredScope)
    {
        System.Diagnostics.Debug.Assert(_readyOwnedDisposalScope is null &&
            _readyServiceScope.Context is null && deferredScope.Context is not null);
        _readyServiceScope = deferredScope;
    }

    internal void ObserveReadyInvocation(
        SharpLinkServer server, ref NStudyServerBindings.Use binding, ref IDisposable? requestScope)
    {
        TransferDetachedOwnership(server, ref binding, ref requestScope);
        var invocation = _detachedResponse;
        var scoped = _readyCallContext is not null;
        if (scoped)
            _readyDetachedExecutionContext = ExecutionContext.Capture();
        if (_readyServiceScope.Context is { } scopeContext)
        {
            if (_readyDetachedExecutionContext is not null)
            {
                // A source's registration itself can execute application code.
                // Run it in the same context as the former scope observer.
                ExecutionContext.Run(scopeContext, ObserveReadyScopeContext, this);
                return;
            }
            var scope = _readyServiceScope;
            _readyServiceScope = default;
            invocation = _detachedResponse = SharpLinkServer.RestoreDeferredCallServiceTail(invocation, in scope);
        }

        // The response runs in the pushed call context. The detached consumer
        // still releases the original binding and log scope outside that push.
        // If its context cannot flow, register the response here as before.
        if (invocation.IsCompleted || scoped && _readyDetachedExecutionContext is null)
        {
            ResumeReadyUnderContext();
            return;
        }

        // The owner, not the ValueTask source, carries the request ExecutionContext.
        // A source may be wrapped by its own async observer. Do not require that
        // observer's registration flags to match ours. Do not capture a scheduler.
        // A racing callback may finish and return this state; no access afterwards.
        WaitForReadyInvocation(invocation);
    }

    private void ObserveReadyScope()
    {
        var invocation = _detachedResponse;
        if (invocation.IsCompleted)
            ResumeReadyUnderContext();
        else
            WaitForReadyInvocation(invocation);
    }

    private void WaitForReadyInvocation(ValueTask invocation)
        => invocation.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(
            _readyInvocationContinuation ??= ResumeReadyUnderContext);

    // Start and any raw registration run in the scope's original context.
    // The synchronous async entry restores the caller even if a source changes
    // ambient values; its result remains readable after a racing callback.
#pragma warning disable CS1998
    private async ValueTask<bool> ConsumeReadyScope(ExecutionContext context)
    {
        ExecutionContext.Restore(context);
        var scope = _readyServiceScope;
        _readyServiceScope = default;
        if (_readyOwnedDisposalScope is { } startedScope)
        {
            _readyOwnedDisposalScope = null;
            _detachedResponse = ServiceLease.FinishStartedCallDisposalAsync(
                startedScope, default, ConsumeCompletedValueTask(_detachedResponse));
            return false;
        }

        if (ConsumeCompletedValueTask(_detachedResponse) is { } handlerFailure)
        {
            _detachedResponse = SharpLinkServer.FinishFailedReadyCallServiceScope(scope.Cleanup, handlerFailure);
            return false;
        }
        if (!scope.Cleanup.TryGetOwnedAsyncDisposal(out var providerScope, out var service))
        {
            _detachedResponse = scope.Cleanup.DisposeAsync();
            return false;
        }

        ValueTask disposal = default;
        Exception? failure = null;
        ExecutionContext? continuationContext = null;
        var pending = false;
        try
        {
            disposal = service.DisposeAsync();
            pending = !disposal.IsCompleted;
            if (pending)
                continuationContext = ExecutionContext.Capture();
            else
                disposal.GetAwaiter().GetResult();
        }
        catch (Exception exception)
        {
            pending = false;
            failure = exception;
        }

        if (continuationContext is not null)
        {
            _readyOwnedDisposalScope = providerScope;
            _readyServiceScope = new(default, continuationContext);
            _detachedResponse = disposal;
            // A synchronous callback may complete and return this owner. The
            // async entry returns a stack-local result; do not touch fields.
            WaitForReadyInvocation(disposal);
            return true;
        }

        _detachedResponse = ServiceLease.FinishStartedCallDisposalAsync(
            providerScope, pending ? disposal : default, failure);
        return false;
    }
#pragma warning restore CS1998

    private static Exception? ConsumeCompletedValueTask(ValueTask task)
    {
        try
        {
            task.GetAwaiter().GetResult();
            return null;
        }
        catch (Exception exception)
        {
            return exception;
        }
    }

    private void ResumeReadyUnderContext()
    {
        if (_readyServiceScope.Context is { } scopeContext)
        {
            if (ConsumeReadyScope(scopeContext).GetAwaiter().GetResult())
                return;
            var disposal = _detachedResponse;
            if (!disposal.IsCompleted)
            {
                // Same physical owner; it may now await disposal instead of
                // the handler. Touch no state after registering the callback.
                WaitForReadyInvocation(disposal);
                return;
            }
        }
        var context = _readyExecutionContext!;
        _readyExecutionContext = null;
        if (_readyCallContext is null)
        {
            // The unscoped callback runs both halves under the same context.
            ExecutionContext.Run(context, ResumeReadyContext, this);
            return;
        }
        var detachedContext = _readyDetachedExecutionContext;
        _readyDetachedExecutionContext = null;
        // Physical release cannot return the state until the detached consumer
        // finishes. Run restores the producer context between the two halves.
        ExecutionContext.Run(context, ResumeReadyContext, this);
        if (detachedContext is null)
            ObserveDetachedCompletion();
        else
            ExecutionContext.Run(detachedContext, ObserveReadyResponseContext, this);
    }

    private void ResumeReadyInvocation()
    {
        var server = _detachedServer!;
        var invocation = _detachedResponse;
        var connection = _readyConnection!;
        var cancellationMap = _readyCancellationMap!;
        var writer = _readyWriter!;
        var packet = _readyPacket;
        var permit = _readyPermit;
        var callContext = _readyCallContext;
        var metadata = _readyMetadata;
        var method = _readyMethod;
        var invokeToken = _readyInvokeToken;
        var requestId = RequestId;

        _detachedResponse = default;
        _readyConnection = null;
        _readyCancellationMap = null;
        _readyWriter = null;
        _readyPacket = default;
        _readyPermit = default;
        _readyCallContext = null;
        _readyMetadata = null;
        _readyMethod = default;
        _readyInvokeToken = default;

        // Do not consume the original invocation here: the existing response
        // helper owns GetResult, metric completion, response/error mapping, send
        // ownership, and physical cleanup. It now starts after handler completion,
        // so it only suspends for an actual response send wait.
        _detachedResponse = server.CompleteReadyPayloadResponse(
            invocation, connection, requestId, writer, packet, this,
            cancellationMap, callContext, metadata, method, invokeToken, permit);

        // Physical cleanup may already have run. The existing two-party join
        // protects this instance until result, binding and request scope finish.
        if (callContext is null)
            ObserveDetachedCompletion();
    }
}

internal sealed partial class SharpLinkServer
{
    internal ValueTask CompleteReadyPayloadResponse(
        ValueTask invocation, ServerConnectionState connection, long requestId,
        IRpcByteBufferWriter writer, PacketToken packet, ServerCallCancellationState callState,
        StripedLongMap<ServerCallCancellationState> cancellationMap,
        SharpLinkCallContextSnapshot? callContext, SharpLinkMetadata? metadata,
        RpcMethodDescriptor method, CancellationToken invokeToken,
        ServerDispatchPermit permit)
        => AwaitDispatchRpcAsync(invocation, connection.Session, requestId, writer, packet,
            callState, cancellationMap, connection, callContext, metadata, method, invokeToken, permit);
}
