namespace SharpLink.Runtime;

/// <summary>Receives a queued request's failure while its send pump still owns the frame.</summary>
internal interface IRequestEmissionFailureObserver
{
    void OnRequestEmissionFailure(long requestId, Exception exception);
}

/// <summary>Receives a physical flush result without exposing or owning the frame.</summary>
internal interface IFrameFlushCompletion
{
    // The pump calls this on the same boundary as its other receipts. Do not run user code here.
    void Complete(Exception? exception);
}

/// <summary>
/// Transfers one encoded frame and its backing writer to the session send pump.
/// Only the pump may return the owner after the frame has been flushed or drained.
/// </summary>
internal readonly struct OwnedFrame
{
    private readonly object? _completionState;

    internal OwnedFrame(
        IRpcByteBufferWriter owner,
        bool forceFlush,
        TaskCompletionSource<bool>? flushCompletion,
        bool isProtocolProgress,
        IRequestEmissionFailureObserver? failureObserver = null,
        InputHeadEmission? inputHead = null)
        : this(owner, forceFlush, (object?)flushCompletion ?? (object?)inputHead ?? failureObserver, isProtocolProgress)
    {
    }

    internal static OwnedFrame WithDirectCompletion(
        IRpcByteBufferWriter owner, bool forceFlush, IFrameFlushCompletion completion, bool isProtocolProgress)
        => new(owner, forceFlush, (object)completion, isProtocolProgress);

    private OwnedFrame(IRpcByteBufferWriter owner, bool forceFlush, object? completion, bool isProtocolProgress)
    {
        Owner = owner;
        Memory = owner.WrittenMemory;
        Length = owner.WrittenCount;
        ForceFlush = forceFlush;
        IsProtocolProgress = isProtocolProgress;

        _completionState = completion;
    }

    public IRpcByteBufferWriter Owner { get; }

    public ReadOnlyMemory<byte> Memory { get; }

    public int Length { get; }

    public bool ForceFlush { get; }

    /// <summary>
    /// True when the frame carries protocol progress (ping/pong, window
    /// update, go-away) rather than RPC data. The send pump admits and
    /// drains progress frames against a small reserved byte headroom and a
    /// bounded priority burst so stream saturation cannot starve them.
    /// </summary>
    public bool IsProtocolProgress { get; }

    internal bool HasEmissionObservation => _completionState is not null;

    internal void CompleteEmission(Exception? failure)
    {
        if (_completionState is TaskCompletionSource<bool> completion)
        {
            if (failure is null)
                completion.TrySetResult(true);
            else
                completion.TrySetException(failure);
        }
        else if (_completionState is InputHeadEmission inputHead)
        {
            inputHead.CompletePhysical(failure);
        }
        else if (_completionState is IFrameFlushCompletion directCompletion)
        {
            directCompletion.Complete(failure);
        }
    }

    public IRequestEmissionFailureObserver? FailureObserver
        => _completionState as IRequestEmissionFailureObserver;
}
