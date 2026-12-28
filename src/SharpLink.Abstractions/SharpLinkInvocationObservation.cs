namespace SharpLink.Abstractions;

/// <summary>An optional, retainable observation of the typed invocation, independent of its pooled continuation.</summary>
public sealed class SharpLinkInvocationObservation
{
    private readonly long _started = Stopwatch.GetTimestamp();

    internal SharpLinkInvocationObservation() { }

    private SharpLinkMetadata? _headers;
    private SharpLinkMetadata? _trailers;

    /// <summary>Gets metadata from the outbound call's response, or null when absent.</summary>
    public SharpLinkMetadata? ResponseHeaders => Volatile.Read(ref _headers);

    /// <summary>Gets metadata from the final output frame. Read after consuming the stream to completion.</summary>
    public SharpLinkMetadata? ResponseTrailers => Volatile.Read(ref _trailers);

    internal void RecordHeaders(SharpLinkMetadata? headers) => Volatile.Write(ref _headers, headers);
    internal void RecordTrailers(SharpLinkMetadata? trailers) => Volatile.Write(ref _trailers, trailers);

    /// <summary>Gets the latest physical completion status.</summary>
    public SharpLinkInvocationStatus Status { get; private set; }
    /// <summary>Gets the structured code on failure.</summary>
    public SharpLinkErrorCode? ErrorCode { get; private set; }
    /// <summary>Gets the observed exception, including cancellation.</summary>
    public Exception? Exception { get; private set; }
    /// <summary>Gets the elapsed time from the first observation request.</summary>
    public TimeSpan Elapsed { get; private set; }

    internal void Record(Exception? failure)
    {
        Elapsed = Stopwatch.GetElapsedTime(_started);
        if (failure is null)
        {
            if (Status == SharpLinkInvocationStatus.Pending)
                Status = SharpLinkInvocationStatus.Succeeded;
            return;
        }
        Exception = failure;
        var cancelled = failure is OperationCanceledException or SharpLinkException { Code: SharpLinkErrorCode.Cancelled };
        Status = cancelled ? SharpLinkInvocationStatus.Cancelled : SharpLinkInvocationStatus.Failed;
        ErrorCode = cancelled ? SharpLinkErrorCode.Cancelled :
            failure is SharpLinkException rpc ? rpc.Code : SharpLinkErrorCode.Internal;
    }
}
