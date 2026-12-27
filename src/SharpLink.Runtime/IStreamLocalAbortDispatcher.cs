namespace SharpLink.Runtime;

internal enum StreamLocalAbortResult : byte
{
    None,
    Claimed,
    ExistingTerminal,
    ConsumerOwnsCancellation
}

/// <summary>
/// Strong local receive-stream termination used after the owning logical RPC has selected a
/// terminal result. Unlike peer StreamComplete, this boundary must stop buffered user-visible
/// delivery immediately while preserving receive-credit accounting for discarded items.
/// </summary>
internal interface IStreamLocalAbortDispatcher
{
    long CapturePhysicalLeaseGeneration();

    void AllowLateAbandonment(long generation);

    StreamLocalAbortResult TryCompleteLocalAbort(long generation, Exception? exception);

    ValueTask RetireLocalAbortBufferAsync(long generation);

    ValueTask JoinDisposalAsync(long generation);

    // Keep the original friend-assembly entry points for existing clients.
    void CompleteLocalAbort(Exception? exception);

    void RetireLocalAbortBuffer();
}
