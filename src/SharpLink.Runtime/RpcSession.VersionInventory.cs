namespace SharpLink.Runtime;

internal sealed partial class RpcSession
{
    private ulong _versionInventoryIssued;
    private ulong _versionInventoryReceived;
    private Guid _versionInventoryPublisher;
    private long _versionInventoryRevision = -1;
    private PendingVersionInventory? _versionInventory;

    internal int VersionInventoryReplyCapacity
        => ContractBindingWire.GetInventoryCapacity(Math.Min(
            NegotiatedMaxFramePayloadBytes, GetOrCreatePump().MaxNormalFrameBytes - ProtocolV3Constants.HeaderBytes));

    internal bool HasVersionSessionAuthority(VersionSessionAuthority authority)
    {
        lock (_preparedBindingGate)
            return _versionSessionAuthority != default && _versionSessionAuthority == authority;
    }

    internal SharpLinkVersionSession? ReadObservedVersionSession()
    {
        lock (_preparedBindingGate)
            return _versionSessionAuthority == default ? null : WireVersionInventorySnapshot.ToVersionSession(_versionSessionAuthority);
    }

    internal Task<WireVersionInventorySnapshot> QueryVersionInventoryCoreAsync(CancellationToken cancellationToken)
        => QueryPeerVersionInventoryFrameAsync(RpcSessionRole.Client, null, cancellationToken);

    internal Task<WireVersionInventorySnapshot> QueryClientVersionInventoryCoreAsync(VersionSessionAuthority authority, CancellationToken cancellationToken)
        => QueryPeerVersionInventoryFrameAsync(RpcSessionRole.Server, authority, cancellationToken);

    private async Task<WireVersionInventorySnapshot> QueryPeerVersionInventoryFrameAsync(RpcSessionRole role,
        VersionSessionAuthority? authority, CancellationToken cancellationToken)
    {
        EnsureContractBindingReady(role);
        cancellationToken.ThrowIfCancellationRequested();
        using var timer = new CancellationTokenSource(ContractBindingTimeout, RuntimeContext.TimeProvider);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(LifetimeToken, timer.Token, cancellationToken);
        var ct = budget.Token;
        PendingVersionInventory pending;
        lock (_preparedBindingGate)
        {
            if (_versionInventory is not null || _schemaQuery is not null)
                throw new SharpLinkException(SharpLinkErrorCode.ResourceExhausted, "A private inventory query is already pending.");
            pending = new(checked(++_versionInventoryIssued), authority);
            _versionInventory = pending;
        }
        try
        {
            await SendVersionInventoryFrameAsync(ContractBindingWire.InventoryQuery, pending.Operation, null, authority, ct)
                .ConfigureAwait(false);
            var snapshot = await pending.Completion.Task.WaitAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return snapshot;
        }
        catch (OperationCanceledException) when (timer.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new SharpLinkException(SharpLinkErrorCode.DeadlineExceeded, "The private inventory query expired.");
        }
        finally
        {
            // A read-only request owns no remote binding. A late reply can simply be ignored.
            lock (_preparedBindingGate)
                _versionInventory = null;
        }
    }

    internal void OnVersionInventoryReply(ulong operation, ReadOnlySequence<byte> payload)
    {
        EnsureContractBindingReady(Role);
        PendingVersionInventory? pending;
        lock (_preparedBindingGate)
        {
            if (operation > _versionInventoryIssued)
                throw InvalidContractBindingFrame("Inventory reply does not match an issued query.");
            if (_schemaQuery is { } query && query.Operation == operation)
            {
                query.Completion.TrySetResult(ContractBindingWire.ReadSchemaResult(payload, query.ContractId));
                return;
            }
            pending = _versionInventory;
            if (pending?.Operation != operation)
                return;
        }
        var snapshot = ContractBindingWire.ReadInventory(payload);
        lock (_preparedBindingGate)
        {
            if (!ReferenceEquals(_versionInventory, pending))
                return;
            var authority = pending!.Authority ?? _versionSessionAuthority;
            if ((authority != default && authority != snapshot.Authority) ||
                (Role == RpcSessionRole.Client && snapshot.PublisherEpoch != snapshot.Authority.RegistryEpoch))
                throw InvalidContractBindingFrame("Private inventory did not name the current physical Session and publisher.");
            if (snapshot.Status == WireVersionInventoryStatus.Current)
            {
                if ((_versionInventoryPublisher != default && _versionInventoryPublisher != snapshot.PublisherEpoch) ||
                    snapshot.Revision < _versionInventoryRevision)
                    throw InvalidContractBindingFrame("Private inventory changed publisher or regressed revision on this Session.");
                if (Role == RpcSessionRole.Client)
                    _versionSessionAuthority = snapshot.Authority;
                _versionInventoryPublisher = snapshot.PublisherEpoch;
                _versionInventoryRevision = snapshot.Revision;
            }
            pending.Completion.TrySetResult(snapshot);
        }
    }

    internal void ValidateVersionInventoryQueryAuthority(VersionSessionAuthority authority)
    {
        EnsureContractBindingReady(RpcSessionRole.Client);
        lock (_preparedBindingGate)
        {
            if (_versionSessionAuthority != default && _versionSessionAuthority != authority)
                throw InvalidContractBindingFrame("Private client inventory query named another physical Session.");
        }
    }

    internal ValueTask SendVersionInventoryReplyAsync(ulong operation, WireVersionInventorySnapshot snapshot, CancellationToken ct)
    {
        EnsureContractBindingReady(Role);
        AdvanceInventoryOperation(operation);
        return SendVersionInventoryFrameAsync(ContractBindingWire.InventoryReply, operation, snapshot, null, ct);
    }

    private void AdvanceInventoryOperation(ulong operation)
    {
        // Only the receive loop answers a query; this sequence is independent of outgoing queries.
        if (operation <= _versionInventoryReceived)
            throw InvalidContractBindingFrame("Private inventory query did not advance.");
        _versionInventoryReceived = operation;
    }

    private async ValueTask SendVersionInventoryFrameAsync(ProtocolV2FrameType type, ulong operation,
        WireVersionInventorySnapshot? snapshot, VersionSessionAuthority? queryAuthority, CancellationToken ct,
        long? schemaContract = null, SchemaInventoryResult? schemaResult = null)
    {
        var writer = RentFrameWriter();
        var ownsWriter = true;
        try
        {
            using (writer.BeginPacketScope(type, ProtocolV2FrameFlags.None, operation))
            {
                if (schemaContract.HasValue)
                    ContractBindingWire.WriteSchemaQuery(writer, schemaContract.Value);
                else if (schemaResult.HasValue)
                    ContractBindingWire.WriteSchemaResult(writer, schemaResult.Value,
                        Math.Min(NegotiatedMaxFramePayloadBytes, GetOrCreatePump().MaxNormalFrameBytes - ProtocolV3Constants.HeaderBytes));
                else if (snapshot is not null)
                    ContractBindingWire.WriteInventory(writer, snapshot);
                else if (queryAuthority is { } authority)
                    ContractBindingWire.WriteInventoryQueryAuthority(writer, authority);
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

    private sealed class PendingVersionInventory(ulong operation, VersionSessionAuthority? authority)
    {
        internal ulong Operation { get; } = operation;
        internal VersionSessionAuthority? Authority { get; } = authority;
        internal TaskCompletionSource<WireVersionInventorySnapshot> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
