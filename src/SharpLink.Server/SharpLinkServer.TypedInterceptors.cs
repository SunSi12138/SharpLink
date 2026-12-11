namespace SharpLink.Server;

internal sealed partial class SharpLinkServer
{
    private readonly record struct InvocationMethod(RpcMethodDescriptor Descriptor, RpcMetricIdentity MetricIdentity,
        RpcGeneratedUnaryInterceptors? TypedInterceptors);

    // Capture after the selected service registration admitted execution. Later
    // policy edits cannot affect the current call even if legacy middleware suspends.
    private InvocationMethod CaptureTypedInvocation(in PreparedMethodFacts facts, ServiceRegistration registration,
        out RpcGeneratedMethodExecutor execute)
    {
        var method = facts.Descriptor;
        var typed = TypedInterceptors.Capture();
        if (typed is not null && !typed.AppliesTo(in method))
            typed = null;
        execute = typed is not null && !facts.SupportsUnaryInterception
            ? RejectMissingTypedInterception
            : registration.GetPreparedExecutor(facts.ExecutorSlot);
        return new InvocationMethod(method, registration.GetPreparedMethodMetricIdentity(facts.ExecutorSlot), typed);
    }

    // Run inside legacy middleware, so lack of generated support cannot bypass authorization.
    private static ValueTask RejectMissingTypedInterception(object service, IRpcGeneratedServerBridge bridge,
        in RpcMethodDescriptor method, long requestId, ReadOnlySequence<byte> arguments, IBufferWriter<byte>? output,
        CancellationToken cancellationToken, in RpcGeneratedEntryDeadline entryDeadline)
        => ValueTask.FromException(new SharpLinkException(SharpLinkErrorCode.FailedPrecondition,
            "Regenerate the local service to enable typed interception."));
}
