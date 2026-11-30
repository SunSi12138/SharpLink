namespace SharpLink.Server;

/// <summary>
/// Copyable handle to a unique request permit. Generation zero identifies the
/// original heap owner; a positive generation identifies a connection-owned plain slot.
/// Only real admitted handles enter dispatch and its cleanup continuations.
/// </summary>
internal readonly struct ServerDispatchPermit
{
    private readonly object _owner;
    private readonly long _generation;

    internal ServerDispatchPermit(ServerRequestPermit permit)
    {
        _owner = permit;
        _generation = 0;
    }

    internal ServerDispatchPermit(ServerConnectionState connection, long generation)
    {
        _owner = connection;
        _generation = generation;
    }

    internal bool IsReserved => _generation == 0
        ? ((ServerRequestPermit)_owner).IsReserved
        : ((ServerConnectionState)_owner).IsPlainRequestPermitReserved(_generation);

    internal bool IsActive => _generation == 0
        ? ((ServerRequestPermit)_owner).IsActive
        : ((ServerConnectionState)_owner).IsPlainRequestPermitActive(_generation);

    internal void Activate()
    {
        if (_generation == 0)
            ((ServerRequestPermit)_owner).Activate();
        else
            ((ServerConnectionState)_owner).ActivatePlainRequestPermit(_generation);
    }

    internal bool TryAcquireDecodePermit(long retainedCompressedBytes, out ServerDecodePermit? decodePermit)
    {
        if (_generation == 0)
            return ((ServerRequestPermit)_owner).TryAcquireDecodePermit(retainedCompressedBytes, out decodePermit);
        ArgumentOutOfRangeException.ThrowIfNegative(retainedCompressedBytes);
        decodePermit = null;
        return false;
    }

    internal bool TryAcquireDecodePermit(ServerRetainedCompressedPermit retainedPermit, out ServerDecodePermit? decodePermit)
    {
        if (_generation == 0)
            return ((ServerRequestPermit)_owner).TryAcquireDecodePermit(retainedPermit, out decodePermit);
        ArgumentNullException.ThrowIfNull(retainedPermit);
        decodePermit = null;
        return false;
    }

    internal void ReleaseDecodeResources()
    {
        if (_generation == 0)
            ((ServerRequestPermit)_owner).ReleaseDecodeResources();
        else if (IsActive)
            throw new InvalidOperationException("Decode resources cannot be detached after call activation.");
    }

    internal void TransferDecodedBytesTo(ServerCallCancellationState callState)
    {
        if (_generation == 0)
            ((ServerRequestPermit)_owner).TransferDecodedBytesTo(callState);
        else
            ArgumentNullException.ThrowIfNull(callState);
    }

    internal void Dispose()
    {
        if (_generation == 0)
            ((ServerRequestPermit)_owner).Dispose();
        else
            ((ServerConnectionState)_owner).ReleasePlainRequestPermit(_generation);
    }
}
