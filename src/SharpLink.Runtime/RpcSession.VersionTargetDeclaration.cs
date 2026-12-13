namespace SharpLink.Runtime;

internal sealed partial class RpcSession
{
    private ulong _versionTargetDeclarationIssued;
    private ulong _versionTargetDeclarationReceived;
    private PendingVersionTargetDeclaration? _versionTargetDeclaration;

    internal bool SupportsVersionTargetDeclaration => SupportsVersionCoordination &&
        (NegotiatedCapabilities & ContractBindingWire.TargetDeclarationCapability) != 0;

    internal async Task<WireVersionTargetDeclarationReply> DeclareVersionTargetCoreAsync(
        WireVersionTargetDeclaration declaration, CancellationToken cancellationToken)
    {
        EnsureContractBindingReady(RpcSessionRole.Client);
        if (!SupportsVersionTargetDeclaration)
            throw new SharpLinkException(SharpLinkErrorCode.FailedPrecondition, "The peer did not negotiate target declarations.");
        cancellationToken.ThrowIfCancellationRequested();
        using var timer = new CancellationTokenSource(ContractBindingTimeout, RuntimeContext.TimeProvider);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(LifetimeToken, timer.Token, cancellationToken);
        var ct = budget.Token;
        PendingVersionTargetDeclaration pending;
        lock (_preparedBindingGate)
        {
            if (_versionTargetDeclaration is not null)
                throw new SharpLinkException(SharpLinkErrorCode.ResourceExhausted, "A target declaration is already pending.");
            pending = new(checked(++_versionTargetDeclarationIssued), declaration);
            _versionTargetDeclaration = pending;
        }
        try
        {
            await SendVersionTargetFrameAsync(pending.Operation, declaration, null, ct).ConfigureAwait(false);
            var reply = await pending.Completion.Task.WaitAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return reply;
        }
        catch (OperationCanceledException) when (timer.IsCancellationRequested &&
            !cancellationToken.IsCancellationRequested && !LifetimeToken.IsCancellationRequested)
        {
            throw new SharpLinkException(SharpLinkErrorCode.DeadlineExceeded, "The target declaration expired.");
        }
        finally
        {
            // There is no remote grant to unwind. An expired request can ignore its late reply.
            lock (_preparedBindingGate)
                _versionTargetDeclaration = null;
        }
    }

    internal void OnVersionTargetDeclarationReply(ulong operation, ReadOnlySequence<byte> payload)
    {
        ValidateVersionTargetFrame(RpcSessionRole.Client);
        lock (_preparedBindingGate)
        {
            if (operation == 0 || operation > _versionTargetDeclarationIssued)
                throw InvalidContractBindingFrame("The target reply does not match an issued declaration.");
            if (_versionTargetDeclaration is not { } pending || operation != pending.Operation)
                return;

            var reply = ContractBindingWire.ReadTargetDeclarationReply(payload);
            if (reply.Declaration != pending.Declaration ||
                (_versionSessionAuthority != default && _versionSessionAuthority != reply.Authority))
                throw InvalidContractBindingFrame("The target reply changed the declaration or physical authority.");
            _versionSessionAuthority = reply.Authority;
            pending.Completion.TrySetResult(reply);
        }
    }

    internal void AcceptVersionTargetDeclarationOperation(ulong operation)
    {
        ValidateVersionTargetFrame(RpcSessionRole.Server);
        if (operation <= _versionTargetDeclarationReceived)
            throw InvalidContractBindingFrame("The target declaration did not advance on this physical Session.");
        _versionTargetDeclarationReceived = operation;
    }

    internal ValueTask SendVersionTargetDeclarationReplyAsync(
        ulong operation, WireVersionTargetDeclarationReply reply, CancellationToken ct)
        => SendVersionTargetFrameAsync(operation, reply.Declaration, reply, ct);

    private void ValidateVersionTargetFrame(RpcSessionRole role)
    {
        EnsureContractBindingReady(role);
        if (!SupportsVersionTargetDeclaration)
            throw InvalidContractBindingFrame("Target declaration was not negotiated on this physical Session.");
    }

    private async ValueTask SendVersionTargetFrameAsync(ulong operation, WireVersionTargetDeclaration declaration,
        WireVersionTargetDeclarationReply? response, CancellationToken ct)
    {
        var writer = RentFrameWriter();
        var ownsWriter = true;
        try
        {
            var type = response.HasValue ? ContractBindingWire.TargetDeclarationReply : ContractBindingWire.TargetDeclaration;
            using (writer.BeginPacketScope(type, ProtocolV2FrameFlags.None, operation))
            {
                if (response is { } reply)
                    ContractBindingWire.WriteTargetDeclarationReply(writer, reply);
                else
                    ContractBindingWire.WriteTargetDeclaration(writer, declaration);
            }
            ownsWriter = false;
            await SendPacketAndFlushAsync(writer, ct).ConfigureAwait(false);
        }
        finally
        {
            if (ownsWriter)
                RuntimeContext.Buffers.Return(writer);
        }
    }

    private sealed class PendingVersionTargetDeclaration(ulong operation, WireVersionTargetDeclaration declaration)
    {
        internal ulong Operation { get; } = operation;
        internal WireVersionTargetDeclaration Declaration { get; } = declaration;
        internal TaskCompletionSource<WireVersionTargetDeclarationReply> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
