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
        InputHeadEmission? inputHead = null)
        : this(owner, forceFlush, (object?)flushCompletion ?? inputHead, isProtocolProgress)
    {
    }

    // The sealed pool writer exposes the full frame in its written memory.
    internal OwnedFrame(PooledByteBufferWriter owner, ReadOnlyMemory<byte> memory, bool isProtocolProgress)
    {
        Owner = owner;
        Memory = memory;
        Length = memory.Length;
        IsProtocolProgress = isProtocolProgress;
    }

    internal static OwnedFrame WithFailureObserver(
        IRpcByteBufferWriter owner, bool forceFlush, IRequestEmissionFailureObserver observer,
        bool isProtocolProgress, ReadOnlySpan<byte> header)
    {
        // Only the sealed pool writer guarantees array-backed memory through return.
        // A custom MemoryManager may fail on every access after publication. Capture
        // its ID in the existing completion slot while the producer has the header.
        object completion = owner is PooledByteBufferWriter
            ? observer
            : new RequestFailure(observer, ReadRequestId(header));
        return new(owner, forceFlush, completion, isProtocolProgress);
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

    // Only the synchronous stream-control senders use these factories. Neither
    // owns a receipt, so a rare Cancel waiting on credit can use the existing
    // state slot without enlarging every data frame.
    internal static OwnedFrame WindowUpdate(IRpcByteBufferWriter owner)
        => new(owner, forceFlush: false, completion: null, isProtocolProgress: true) { IsWindowUpdate = true };

    internal static OwnedFrame Cancel(IRpcByteBufferWriter owner, long requiredUpdates)
        => new(owner, forceFlush: false, completion: requiredUpdates == 0 ? null : (object)requiredUpdates,
            isProtocolProgress: false)
        { RequiresWindowUpdates = requiredUpdates != 0 };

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

    internal bool IsWindowUpdate { get; private init; }
    internal bool RequiresWindowUpdates { get; private init; }
    internal long RequiredWindowUpdates => (long)_completionState!;

    internal InputHeadEmission? InputHead => _completionState as InputHeadEmission;
    internal TaskCompletionSource<bool>? FlushCompletion => _completionState as TaskCompletionSource<bool>;

    internal bool HasEmissionObservation => _completionState is not null && !RequiresWindowUpdates;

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

    internal readonly record struct RequestFailure(IRequestEmissionFailureObserver Observer, long RequestId);

    internal RequestFailure? CaptureRequestFailure() => _completionState switch
    {
        RequestFailure captured => captured,
        IRequestEmissionFailureObserver observer => new RequestFailure(observer, ReadRequestId(Memory.Span)),
        _ => null
    };

    private static long ReadRequestId(ReadOnlySpan<byte> header)
        => BinaryPrimitives.ReadInt64LittleEndian(header.Slice(7, sizeof(long)));
}
