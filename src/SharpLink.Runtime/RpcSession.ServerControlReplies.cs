namespace SharpLink.Runtime;

internal sealed partial class RpcSession
{
    // An ordinary reply can be waiting for capacity or a flush while the
    // progress lane is already writable. Seal only at the actual GoAway send:
    // a draining listener can still reject Bind during a long OneWay drain.
    private const int ControlRepliesSealed = int.MinValue;
    private int _serverControlReplies;
    private TaskCompletionSource? _serverControlRepliesDrained;

    private static int ServerReplyBit(ProtocolV2FrameType type) => type switch
    {
        ContractBindingWire.BindAck => 1,
        ContractBindingWire.InventoryReply => 2,
        ContractBindingWire.TargetDeclarationReply => 4,
        ContractBindingWire.InventoryQuery => 8,
        ContractBindingWire.Coordination => 16,
        _ => 0
    };

    internal void EnsureServerBindingControl() => EnsureBindingRetirementPhase(RpcSessionRole.Server);

    // Register after parsing and operation checks, outside all registry locks.
    // Every holder must have a finite send budget and settle its actual flush.
    internal bool TryBeginServerControlReply(ProtocolV2FrameType type)
    {
        EnsureServerBindingControl();
        var bit = ServerReplyBit(type);
        if (bit == 0 || (type == ContractBindingWire.TargetDeclarationReply && !SupportsVersionTargetDeclaration) ||
            (type == ContractBindingWire.Coordination && !SupportsVersionCoordination))
            throw InvalidContractBindingFrame("Unexpected or unnegotiated server control reply.");

        while (true)
        {
            var current = Volatile.Read(ref _serverControlReplies);
            if ((current & ControlRepliesSealed) != 0)
                return false;
            if ((current & bit) != 0)
                throw new SharpLinkException(SharpLinkErrorCode.ResourceExhausted,
                    "A previous server control frame is still awaiting its physical flush.");
            if (Interlocked.CompareExchange(ref _serverControlReplies, current | bit, current) == current)
                return true;
        }
    }

    internal void EndServerControlReply(ProtocolV2FrameType type)
    {
        var bit = ServerReplyBit(type);
        var previous = Interlocked.And(ref _serverControlReplies, ~bit);
        if ((previous & bit) == 0)
            throw new InvalidOperationException("The server reader does not own this control reply.");
        if (previous == (ControlRepliesSealed | bit))
            Volatile.Read(ref _serverControlRepliesDrained)?.TrySetResult();
    }

    internal Task SealServerControlRepliesAsync(CancellationToken ct)
    {
        // A concurrent stop can already own the connection lifecycle while
        // its session is still Ready, or be between the binding and vote
        // phases of MarkDraining. Finish both cuts before closing registration.
        MarkDraining();
        int previous;
        lock (_versionCoordinationGate)
        {
            ScheduleServerVersionDeclineLocked();
            previous = Interlocked.Or(ref _serverControlReplies, ControlRepliesSealed);
        }
        if ((previous & ~ControlRepliesSealed) == 0)
            return Task.CompletedTask;

        // Completion is monotonic once sealed. Publish the waiter before
        // rechecking to cover the final writer leaving during installation.
        var drained = LazyInitializer.EnsureInitialized(ref _serverControlRepliesDrained,
            static () => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        return Volatile.Read(ref _serverControlReplies) == ControlRepliesSealed
            ? Task.CompletedTask : drained.Task.WaitAsync(ct);
    }

    private bool HasServerControlReply(ProtocolV2FrameType type)
        => (Volatile.Read(ref _serverControlReplies) & ServerReplyBit(type)) != 0;
}
