namespace SharpLink.Server;

internal sealed partial class SharpLinkServer
{
    internal readonly record struct InvocationMethod(RpcMethodDescriptor Descriptor, RpcMetricIdentity MetricIdentity,
        RpcServerInterceptorSnapshot Interception, bool UsesCallContextValue)
    {
        internal RpcGeneratedUnaryInterceptors? TypedInterceptors => Interception.Chain;
    }

    private static ValueTask RejectMissingTypedInterception(object service, IRpcGeneratedServerBridge bridge,
        in RpcMethodDescriptor method, long requestId, ReadOnlySequence<byte> arguments, IBufferWriter<byte>? output,
        CancellationToken cancellationToken, in RpcGeneratedEntryDeadline entryDeadline)
        => ValueTask.FromException(new SharpLinkException(SharpLinkErrorCode.FailedPrecondition,
            "Regenerate the local service to enable typed interception."));
}
