namespace SharpLink.Client;

internal sealed partial class PendingRequestTable
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    private PendingCall InstallPagedCall<T>(
        PageEntry[] slots,
        PendingCallKind kind,
        RpcRequestOperation<T> operation,
        IStreamDispatcher? dispatcher,
        RpcDeadline deadline,
        CancellationToken cancellationToken,
        IRpcCodec<T> responseCodec,
        bool hasResponsePayload,
        bool responseNullable,
        IPendingCallCompletionObserver? completionObserver,
        out long id)
    {
        var reservedIndex = Volatile.Read(ref _slots) is null ? GetReservedIndex(slots) : -1;
        while (true)
        {
            for (var attempt = 0; attempt < _capacity; attempt++)
            {
                id = NextRequestId();
                var index = (int)(id & _indexMask);
                if (IsOccupied(slots, index, reservedIndex))
                    continue;

                operation.Initialize(id, responseCodec, hasResponsePayload, responseNullable);
                var call = PendingCall.Rent(
                    this,
                    id,
                    kind,
                    operation,
                    dispatcher,
                    deadline,
                    cancellationToken,
                    completionObserver);
                if (TryInstallPaged(slots, index, call))
                    return call;
            }

            // A capacity reservation guarantees that some physical slot is free. Concurrent
            // registrars can consume the request IDs that map to that slot, so retry another
            // bounded round instead of reporting false resource exhaustion.
            Thread.Yield();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private PendingCall InstallPagedCall(
        PageEntry[] slots,
        PendingCallKind kind,
        IRpcOperation? operation,
        IStreamDispatcher? dispatcher,
        RpcDeadline deadline,
        CancellationToken cancellationToken,
        IPendingCallCompletionObserver? completionObserver,
        out long id)
    {
        var reservedIndex = Volatile.Read(ref _slots) is null ? GetReservedIndex(slots) : -1;
        while (true)
        {
            for (var attempt = 0; attempt < _capacity; attempt++)
            {
                id = NextRequestId();
                var index = (int)(id & _indexMask);
                if (IsOccupied(slots, index, reservedIndex))
                    continue;

                var call = PendingCall.Rent(
                    this,
                    id,
                    kind,
                    operation,
                    dispatcher,
                    deadline,
                    cancellationToken,
                    completionObserver);
                if (TryInstallPaged(slots, index, call))
                    return call;
            }

            // A capacity reservation guarantees that some physical slot is free. Concurrent
            // registrars can consume the request IDs that map to that slot, so retry another
            // bounded round instead of reporting false resource exhaustion.
            Thread.Yield();
        }
    }
}
