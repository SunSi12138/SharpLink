namespace SharpLink.Server;

internal sealed partial class ServerCallCancellationState
{
    private static readonly ContextCallback ResumeReadyContext = static state =>
        ((ServerCallCancellationState)state!).ResumeReadyInvocation();
    private static readonly ContextCallback ObserveReadyResponseContext = static state =>
        ((ServerCallCancellationState)state!).ObserveDetachedCompletion();
    private static readonly ContextCallback ObserveServiceScopeContext = static state =>
        ((ServerCallCancellationState)state!).ObserveServiceScope();
    private static readonly ContextCallback ConsumeServiceScopeContext = static state =>
        ((ServerCallCancellationState)state!).ConsumeServiceScope();
    private static readonly ContextCallback RegisterServiceScopeContext = static state =>
        ((ServerCallCancellationState)state!).RegisterServiceScope();
    private Action? _readyInvocationContinuation;
    private ExecutionContext? _readyExecutionContext;
    private ExecutionContext? _readyDetachedExecutionContext;
    private SharpLinkCallContextSnapshot? _readyCallContext;
    private ServerConnectionState? _readyConnection;
    private StripedLongMap<ServerCallCancellationState>? _readyCancellationMap;
    private IRpcByteBufferWriter? _readyWriter;
    private PacketToken _readyPacket;
    private ServerDispatchPermit _readyPermit;
    private SharpLinkMetadata? _readyMetadata;
    private RpcMethodDescriptor _readyMethod;
    private CancellationToken _readyInvokeToken;
    private SharpLinkServer.PendingServiceScope _readyServiceScope;

    internal bool HasDeferredServiceScope => _readyServiceScope.Context is not null;

    internal void DeferServiceScope(SharpLinkServer.PendingServiceScope scope)
    {
        System.Diagnostics.Debug.Assert(!HasDeferredServiceScope && scope.Context is not null);
        _readyServiceScope = scope;
    }

    internal ValueTask RestoreDeferredServiceScope(ValueTask invocation)
        => SharpLinkServer.RestoreDeferredServiceScope(invocation, TakeServiceScope());

    private SharpLinkServer.PendingServiceScope TakeServiceScope()
    {
        var scope = _readyServiceScope;
        _readyServiceScope = default;
        return scope;
    }

    // Only the original request owner can prepare and launch this handoff. The
    // handler source is still unconsumed, and no request payload is retained.
    internal void PrepareReadyInvocation(
        ValueTask invocation, ServerConnectionState connection,
        StripedLongMap<ServerCallCancellationState> cancellationMap,
        IRpcByteBufferWriter? writer, PacketToken packet, ServerDispatchPermit permit,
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
                // The original scope observer's context also applies to source
                // registration, which may synchronously execute application code.
                ExecutionContext.Run(scopeContext, ObserveServiceScopeContext, this);
                return;
            }
            invocation = _detachedResponse = RestoreDeferredServiceScope(invocation);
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

    private void ObserveServiceScope()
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

    private void RegisterServiceScope() => WaitForReadyInvocation(_detachedResponse);

    private void ConsumeServiceScope()
    {
        var next = SharpLinkServer.ConsumeDeferredServiceScope(_detachedResponse, TakeServiceScope());
        _detachedResponse = next.Invocation;
        _readyServiceScope = next.Scope;
    }

    private void ResumeReadyUnderContext()
    {
        if (_readyServiceScope.Context is { } scopeContext)
        {
            ExecutionContext.Run(scopeContext, ConsumeServiceScopeContext, this);
            if (_readyServiceScope.Context is { } disposalContext)
            {
                // OnCompleted can reenter and release this owner. Access no fields after registration.
                ExecutionContext.Run(disposalContext, RegisterServiceScopeContext, this);
                return;
            }
            var disposal = _detachedResponse;
            if (!disposal.IsCompleted)
            {
                // Keep the same physical owner while disposal is pending.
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
        var writer = _readyWriter;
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
        _detachedResponse = server.CompleteReadyResponse(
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
    internal ValueTask CompleteReadyResponse(
        ValueTask invocation, ServerConnectionState connection, long requestId,
        IRpcByteBufferWriter? writer, PacketToken packet, ServerCallCancellationState callState,
        StripedLongMap<ServerCallCancellationState> cancellationMap,
        SharpLinkCallContextSnapshot? callContext, SharpLinkMetadata? metadata,
        RpcMethodDescriptor method, CancellationToken invokeToken,
        ServerDispatchPermit permit)
        => writer is null
            ? AwaitDispatchRpcNoReturnAsync(invocation, connection.Session, requestId, callState, cancellationMap,
                connection, callContext, metadata, method, invokeToken, permit)
            : AwaitDispatchRpcAsync(invocation, connection.Session, requestId, writer, packet,
                callState, cancellationMap, connection, callContext, metadata, method, invokeToken, permit);
}
