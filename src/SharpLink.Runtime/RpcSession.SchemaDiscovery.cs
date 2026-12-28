namespace SharpLink.Runtime;

internal sealed partial class RpcSession
{
    private sealed class PendingSchema(ulong operation, long contractId)
    {
        internal ulong Operation { get; } = operation;
        internal long ContractId { get; } = contractId;
        internal TaskCompletionSource<SchemaInventoryResult> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private PendingSchema? _schemaQuery;

    internal async ValueTask<SchemaInventoryResult> QuerySchemaAsync(long contractId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureContractBindingReady(RpcSessionRole.Client);
        using var timer = new CancellationTokenSource(ContractBindingTimeout, RuntimeContext.TimeProvider);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(LifetimeToken, timer.Token, cancellationToken);
        PendingSchema pending;
        lock (_preparedBindingGate)
        {
            if (_versionInventory is not null || _schemaQuery is not null)
                throw new SharpLinkException(SharpLinkErrorCode.ResourceExhausted, "A peer inventory read is already pending.");
            pending = new PendingSchema(checked(++_versionInventoryIssued), contractId);
            _schemaQuery = pending;
        }
        try
        {
            await SendVersionInventoryFrameAsync(ContractBindingWire.InventoryQuery, pending.Operation, null, null,
                budget.Token, schemaContract: contractId).ConfigureAwait(false);
            var result = await pending.Completion.Task.WaitAsync(budget.Token).ConfigureAwait(false);
            budget.Token.ThrowIfCancellationRequested();
            if (result.Status != default)
                throw new SharpLinkException(result.Status, $"Peer schema query failed ({result.Status}).");
            return result;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            if (timer.IsCancellationRequested)
                throw new SharpLinkException(SharpLinkErrorCode.DeadlineExceeded, "Peer schema query expired.");
            throw new SharpLinkException(SharpLinkErrorCode.ConnectionClosed, "Peer closed during schema query.");
        }
        finally
        {
            lock (_preparedBindingGate)
                _schemaQuery = null;
        }
    }

    internal ValueTask SendSchemaReplyAsync(ulong operation, SchemaInventoryResult result, CancellationToken ct)
    {
        EnsureContractBindingReady(RpcSessionRole.Server);
        AdvanceInventoryOperation(operation);
        return SendVersionInventoryFrameAsync(ContractBindingWire.InventoryReply, operation, null, null, ct,
            schemaResult: result);
    }
}
