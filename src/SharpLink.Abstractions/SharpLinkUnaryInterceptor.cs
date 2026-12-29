namespace SharpLink.Abstractions;

/// <summary>Read-only facts for one stage of a generated invocation.</summary>
public readonly struct SharpLinkUnaryCallContext
{
    internal SharpLinkUnaryCallContext(RpcMethodDescriptor method, SharpLinkCallContextValue call, CancellationToken cancellationToken,
        long requestId = 0, System.Net.EndPoint? localEndPoint = null, System.Net.EndPoint? remoteEndPoint = null)
    {
        Method = method;
        Call = call;
        CancellationToken = cancellationToken;
        RequestId = requestId;
        LocalEndPoint = localEndPoint;
        RemoteEndPoint = remoteEndPoint;
    }

    /// <summary>The receiving session's request identifier, or zero before outbound dispatch.</summary>
    public long RequestId { get; }
    /// <summary>The receiving session's local endpoint, when available.</summary>
    public System.Net.EndPoint? LocalEndPoint { get; }
    /// <summary>The receiving session's peer endpoint, when available.</summary>
    public System.Net.EndPoint? RemoteEndPoint { get; }

    internal IDeadlineClaimSink? DeadlineSink { get; init; }

    internal SharpLinkUnaryCallContext WithMetadata(SharpLinkMetadata? metadata)
        => new(Method, new SharpLinkCallContextValue(null, null, metadata is { Count: > 0 } ? metadata : null,
            Call.Deadline, Call.Clock), CancellationToken)
        { DeadlineSink = DeadlineSink };

    /// <summary>The generated method descriptor.</summary>
    public RpcMethodDescriptor Method { get; }
    /// <summary>The captured method context, including request metadata and the original time budget.</summary>
    public SharpLinkCallContextValue Call { get; }
    /// <summary>Cancellation for this invocation.</summary>
    public CancellationToken CancellationToken { get; }

    /// <summary>Returns the remaining original budget, or null when no deadline is in effect.</summary>
    public TimeSpan? GetRemainingDeadline()
        => Call.Clock is { } clock && Call.Deadline.HasValue ? Call.Deadline.GetRemaining(clock) : null;

    internal void EnsureProgress(bool recheckAuthentication = true)
    {
        if (Call.Clock is { } clock && Call.Deadline.IsExpired(clock))
        {
            DeadlineSink?.TryClaimDeadline();
            throw new SharpLinkException(SharpLinkErrorCode.DeadlineExceeded, "Request deadline exceeded.");
        }
        if (recheckAuthentication && Call.Authentication?.IsExpiredOn(Call.Clock) == true)
            throw new SharpLinkException(SharpLinkErrorCode.AuthenticationExpired, "Authentication expired.");
        CancellationToken.ThrowIfCancellationRequested();
    }
}

/// <summary>Continues the current Unary stage with the same call identity and a typed request.</summary>
public readonly struct SharpLinkUnaryNext<TRequest, TResponse>
{
    private readonly UnaryStageOwner<TRequest, TResponse> _owner;
    private readonly long _version;
    private readonly int _stage;

    internal SharpLinkUnaryNext(UnaryStageOwner<TRequest, TResponse> owner, long version, int stage)
        => (_owner, _version, _stage) = (owner, version, stage);

    internal bool CanPoolLogicalObservations => _owner.CanPoolLogicalObservations;

    private UnaryStageOwner<TRequest, TResponse> Owner =>
        _owner ?? throw new InvalidOperationException("This continuation is uninitialized.");

    /// <summary>Requests a durable observation of the call's physical outcome. Stages share the same observation.</summary>
    /// <remarks>Call before invoking next. Only the first request allocates an observation.</remarks>
    public SharpLinkInvocationObservation Observe() => Owner.Observe(_version, _stage);

    /// <summary>Continues this stage with the supplied request.</summary>
    /// <remarks>The caller must invoke this at most once before its stage completes and return or await the result once.</remarks>
    public ValueTask<TResponse> InvokeAsync(TRequest request)
        => Owner.InvokeNext(_version, _stage, request);

    /// <summary>Continues an outbound call with replacement metadata. Null clears the metadata.</summary>
    /// <remarks>The captured deadline, cancellation and retry policy remain unchanged.</remarks>
    public ValueTask<TResponse> InvokeAsync(TRequest request, SharpLinkMetadata? metadata)
        => Owner.InvokeNext(_version, _stage, request, replaceMetadata: true, metadata);
}
