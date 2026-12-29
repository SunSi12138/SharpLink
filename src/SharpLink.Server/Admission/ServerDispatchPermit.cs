namespace SharpLink.Server;

/// <summary>
/// Copyable handle to a unique request permit. Generation zero identifies the
/// original heap owner; a positive generation identifies a connection-owned plain slot.
/// Only real admitted handles enter dispatch and its cleanup continuations.
/// </summary>
internal readonly struct ServerDispatchPermit : IDispatchPermitCarrier
{
    private readonly object _owner;
    private readonly long _generation;

    internal ServerDispatchPermit(ServerRequestPermit permit)
    {
        _owner = permit;
        _generation = 0;
    }

    internal ServerDispatchPermit(ServerRequestPermit permit, long generation)
    {
        _owner = permit;
        _generation = generation;
    }

    internal ServerDispatchPermit(ServerConnectionState connection, long generation)
    {
        _owner = connection;
        _generation = generation;
    }

    internal ServerRequestPermit? HeapOwner => _generation == 0 ? (ServerRequestPermit)_owner : null;

    ServerDispatchPermit IDispatchPermitCarrier.AsDispatchPermit() => this;

    internal bool IsReserved => _generation == 0
        ? ((ServerRequestPermit)_owner).IsReserved
        : _owner is ServerRequestPermit pooled
            ? pooled.IsReservedForGeneration(_generation)
            : ((ServerConnectionState)_owner).IsPlainRequestPermitReserved(_generation);

    internal bool IsActive => _generation == 0
        ? ((ServerRequestPermit)_owner).IsActive
        : _owner is ServerRequestPermit pooled
            ? pooled.IsActiveForGeneration(_generation)
            : ((ServerConnectionState)_owner).IsPlainRequestPermitActive(_generation);

    // A draining connection may still create a scoped service for its own
    // admitted call. Neither another connection's permit nor a stale alias
    // of a recycled slot proves ownership of that call.
    internal bool IsActiveFor(ServerConnectionState connection)
        => _owner is ServerRequestPermit heap
            ? heap.IsActiveFor(connection, _generation)
            : ReferenceEquals(_owner, connection) && connection.IsPlainRequestPermitActive(_generation);

    internal void Activate()
    {
        if (_generation == 0)
            ((ServerRequestPermit)_owner).Activate();
        else if (_owner is ServerRequestPermit pooled)
            pooled.Activate(_generation);
        else
            ((ServerConnectionState)_owner).ActivatePlainRequestPermit(_generation);
    }

    internal bool TryAcquireDecodePermit(long retainedCompressedBytes, out ServerDecodePermit? decodePermit)
    {
        if (_generation == 0)
            return ((ServerRequestPermit)_owner).TryAcquireDecodePermit(retainedCompressedBytes, out decodePermit);
        if (_owner is ServerRequestPermit pooled)
            return pooled.TryAcquireDecodePermit(_generation, retainedCompressedBytes, out decodePermit);
        ArgumentOutOfRangeException.ThrowIfNegative(retainedCompressedBytes);
        decodePermit = null;
        return false;
    }

    internal bool TryAcquireDecodePermit(ServerRetainedCompressedPermit retainedPermit, out ServerDecodePermit? decodePermit)
    {
        if (_generation == 0)
            return ((ServerRequestPermit)_owner).TryAcquireDecodePermit(retainedPermit, out decodePermit);
        if (_owner is ServerRequestPermit pooled)
            return pooled.TryAcquireDecodePermit(_generation, retainedPermit, out decodePermit);
        ArgumentNullException.ThrowIfNull(retainedPermit);
        decodePermit = null;
        return false;
    }

    internal void ReleaseDecodeResources()
    {
        if (_generation == 0)
            ((ServerRequestPermit)_owner).ReleaseDecodeResources();
        else if (_owner is ServerRequestPermit pooled)
            pooled.ReleaseDecodeResources(_generation);
        else if (IsActive)
            throw new InvalidOperationException("Decode resources cannot be detached after call activation.");
    }

    internal void TransferDecodedBytesTo(ServerCallCancellationState callState)
    {
        if (_generation == 0)
            ((ServerRequestPermit)_owner).TransferDecodedBytesTo(callState);
        else if (_owner is ServerRequestPermit pooled)
            pooled.TransferDecodedBytesTo(_generation, callState);
        else
            ArgumentNullException.ThrowIfNull(callState);
    }

    internal void Dispose()
    {
        if (_generation == 0)
            ((ServerRequestPermit)_owner).Dispose();
        else if (_owner is ServerRequestPermit pooled)
            pooled.Dispose(_generation);
        else
            ((ServerConnectionState)_owner).ReleasePlainRequestPermit(_generation);
    }
}

// Preserve the size of the original heap owner in suspending code. The tagged
// connection lease is carried only when its slot was actually used.
internal interface IDispatchPermitCarrier
{
    ServerDispatchPermit AsDispatchPermit();
}
