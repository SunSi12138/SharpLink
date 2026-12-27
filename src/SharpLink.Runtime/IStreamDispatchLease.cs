namespace SharpLink.Runtime;

/// <summary>
/// Coordinates StreamManager lookup lifetime with a pooled dispatcher's producer lifetime.
/// This prevents a removed dispatcher from returning to its pool between lookup and dispatch.
/// </summary>
internal interface IStreamDispatchLease
{
    void BindDispatchState(IStreamDispatchState state);

    // A false result leaves an existing owner untouched. A throwing binding may
    // already have captured state and must go through normal detach cleanup.
    bool TryBindDispatchState(IStreamDispatchState state)
    {
        BindDispatchState(state);
        return true;
    }

    ValueTask DispatchAcquiredAsync(ReadOnlySequence<byte> payload, int encodedByteCount);

    void OnDispatchesDrained();
}

internal interface IStreamDispatchState
{
    bool HasActiveDispatches { get; }

    bool IsDetached { get; }

    ValueTask WaitForDispatchesDrainedAsync();

    ValueTask WaitForDetachedAsync(CancellationToken cancellationToken);

    // A local terminal and a late abandonment can both observe an empty pending slot.
    // The route, unlike its dispatcher, is never reused for another call.
    bool TryClaimCancellation() => true;

    void AllowLateAbandonment() { }

    bool TryClaimLateAbandonment() => TryClaimCancellation();

    void Close();
}

// A module may close its output after the original dispatcher has been returned and
// rented again. Keep the captured generation alongside the non-generic reference.
internal interface IStreamPhysicalLeaseOwner
{
    ValueTask DisposeCapturedLeaseAsync(long generation);
}

internal readonly struct StreamPhysicalLease(IStreamPhysicalLeaseOwner owner, long generation)
{
    internal bool IsPresent => owner is not null;
    internal ValueTask CloseAsync() => owner?.DisposeCapturedLeaseAsync(generation) ?? ValueTask.CompletedTask;
}
