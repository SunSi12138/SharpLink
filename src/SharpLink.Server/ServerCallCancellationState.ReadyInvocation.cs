namespace SharpLink.Server;

internal sealed partial class ServerCallCancellationState
{
    private Action? _readyInvocationContinuation;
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
        SharpLinkMetadata? metadata, RpcMethodDescriptor method, CancellationToken invokeToken)
    {
        _detachedResponse = invocation;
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
        if (invocation.IsCompleted)
        {
            ResumeReadyInvocation();
            return;
        }

        // The selected invocation needs no pushed call-context snapshot. Flow the
        // request's existing ExecutionContext and do not capture a scheduler.
        // A racing callback may finish and return this state; no access afterwards.
        invocation.ConfigureAwait(false).GetAwaiter().OnCompleted(
            _readyInvocationContinuation ??= ResumeReadyInvocation);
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
        _readyMetadata = null;
        _readyMethod = default;
        _readyInvokeToken = default;

        // Do not consume the original invocation here: the existing response
        // helper owns GetResult, metric completion, response/error mapping, send
        // ownership, and physical cleanup. It now starts after handler completion,
        // so it only suspends for an actual response send wait.
        _detachedResponse = server.CompleteReadyPayloadResponse(
            invocation, connection, requestId, writer, packet, this,
            cancellationMap, metadata, method, invokeToken, permit);

        // Physical cleanup may already have run. The existing two-party join
        // protects this instance until result, binding and request scope finish.
        ObserveDetachedCompletion();
    }
}

internal sealed partial class SharpLinkServer
{
    internal ValueTask CompleteReadyPayloadResponse(
        ValueTask invocation, ServerConnectionState connection, long requestId,
        IRpcByteBufferWriter writer, PacketToken packet, ServerCallCancellationState callState,
        StripedLongMap<ServerCallCancellationState> cancellationMap,
        SharpLinkMetadata? metadata, RpcMethodDescriptor method, CancellationToken invokeToken,
        ServerDispatchPermit permit)
        => AwaitDispatchRpcAsync(invocation, connection.Session, requestId, writer, packet,
            callState, cancellationMap, connection, null, metadata, method, invokeToken, permit);
}
