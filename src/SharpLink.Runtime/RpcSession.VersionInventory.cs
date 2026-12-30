namespace SharpLink.Runtime;

internal sealed partial class RpcSession
{
    private ulong _versionInventoryIssued;
    private ulong _versionInventoryReceived;
    private Guid _versionInventoryPublisher;
    private long _versionInventoryRevision = -1;
    private PendingVersionInventory? _versionInventory;

    internal int InventoryPayloadCapacity => NormalFramePayloadCapacity;

    internal int VersionInventoryReplyCapacity => ContractBindingWire.GetInventoryCapacity(InventoryPayloadCapacity);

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
        RequireVersionControlReady(role);
        cancellationToken.ThrowIfCancellationRequested();
        using var timer = new CancellationTokenSource(ContractBindingTimeout, RuntimeContext.TimeProvider);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(LifetimeToken, timer.Token, cancellationToken);
        var ct = budget.Token;
        PendingVersionInventory pending;
        lock (_preparedBindingGate)
        {
            RequireVersionControlReady(role);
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
        catch (OutboundFramePhaseException error) when (error.Phase == RpcSessionProtocolPhase.Draining)
        {
            throw VersionControlDraining();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested &&
            ProtocolPhase == RpcSessionProtocolPhase.Draining)
        {
            throw VersionControlDraining();
        }
        catch (OperationCanceledException) when (timer.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new SharpLinkException(SharpLinkErrorCode.DeadlineExceeded, "The private inventory query expired.");
        }
        finally
        {
            // A read-only request owns no remote binding. A late reply can simply be ignored.
            lock (_preparedBindingGate)
            {
                if (!pending.Completion.Task.IsCanceled)
                    _versionInventory = null;
            }
        }
    }

    internal void OnVersionInventoryReply(ulong operation, ReadOnlySequence<byte> payload)
    {
        EnsureBindingRetirementPhase(Role);
        PendingVersionInventory? pending;
        lock (_preparedBindingGate)
        {
            if (operation == 0 || operation > _versionInventoryIssued)
                throw InvalidContractBindingFrame("Inventory reply does not match an issued query.");
            if (_schemaQuery is { } query && query.Operation == operation)
            {
                query.Completion.TrySetResult(ContractBindingWire.ReadSchemaResult(payload, query.ContractId));
                return;
            }
            pending = _versionInventory;
            if (pending?.Operation != operation)
            {
                if (ProtocolPhase == RpcSessionProtocolPhase.Draining)
                    ContractBindingWire.ValidateLateInventoryReply(payload, Role == RpcSessionRole.Client);
                return;
            }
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
                if (ProtocolPhase == RpcSessionProtocolPhase.Draining)
                    return;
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
        EnsureBindingRetirementPhase(RpcSessionRole.Client);
        lock (_preparedBindingGate)
        {
            if (_versionSessionAuthority != default && _versionSessionAuthority != authority)
                throw InvalidContractBindingFrame("Private client inventory query named another physical Session.");
        }
    }

    internal bool AcceptServerInventoryQuery(ulong operation)
    {
        EnsureBindingRetirementPhase(RpcSessionRole.Server);
        AdvanceInventoryOperation(operation);
        return ProtocolPhase == RpcSessionProtocolPhase.Ready;
    }

    internal ValueTask SendServerInventoryReplyAsync(ulong operation, WireVersionInventorySnapshot snapshot, CancellationToken ct)
        => SendServerVersionReplyAsync(ContractBindingWire.InventoryReply, operation, ct, inventory: snapshot);

    internal async ValueTask SendClientInventoryReplyAsync(ulong operation, WireVersionInventorySnapshot snapshot, CancellationToken ct)
    {
        EnsureBindingRetirementPhase(RpcSessionRole.Client);
        AdvanceInventoryOperation(operation);
        if (ProtocolPhase == RpcSessionProtocolPhase.Ready)
        {
            try
            {
                await SendVersionInventoryFrameAsync(ContractBindingWire.InventoryReply, operation, snapshot, null, ct)
                    .ConfigureAwait(false);
                return;
            }
            catch (OutboundFramePhaseException error) when (error.Phase == RpcSessionProtocolPhase.Draining) { }
        }
        // Local pool retirement may leave the server Ready and waiting for
        // its final inventory check. Do not advertise any local registrations.
        var unavailable = new WireVersionInventorySnapshot(snapshot.Authority, snapshot.PublisherEpoch,
            snapshot.Revision, WireVersionInventoryStatus.Unavailable, []);
        await SendVersionInventoryFrameAsync(ContractBindingWire.InventoryReply, operation, unavailable, null, ct)
            .ConfigureAwait(false);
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
                    ContractBindingWire.WriteSchemaResult(writer, schemaResult.Value, InventoryPayloadCapacity);
                else if (snapshot is not null)
                    ContractBindingWire.WriteInventory(writer, snapshot);
                else if (queryAuthority is { } authority)
                    ContractBindingWire.WriteInventoryQueryAuthority(writer, authority);
            }
            ownsWriter = false;
            if (Role == RpcSessionRole.Server && type == ContractBindingWire.InventoryQuery)
                await SendServerVersionControlAsync(writer, null, ct).ConfigureAwait(false);
            else if (Role == RpcSessionRole.Client && snapshot?.Status == WireVersionInventoryStatus.Unavailable)
                await SendDrainingControlReceiptAsync(writer, ct).ConfigureAwait(false);
            else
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
