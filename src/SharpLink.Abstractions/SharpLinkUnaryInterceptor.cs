namespace SharpLink.Abstractions;

/// <summary>Compatibility interface for the original typed Unary registration.</summary>
/// <remarks>New interceptors can implement <see cref="ISharpLinkInterceptor"/>.</remarks>
public interface ISharpLinkUnaryInterceptor
{
    /// <summary>Returns a local result, or returns or awaits the continuation result.</summary>
    /// <remarks>The interceptor is responsible for invoking <paramref name="next"/> at most once before this stage completes.</remarks>
    ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
        TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next);
}

/// <summary>Read-only facts from the original logical Unary invocation.</summary>
public readonly struct SharpLinkUnaryCallContext
{
    internal SharpLinkUnaryCallContext(RpcMethodDescriptor method, SharpLinkCallContextValue call, CancellationToken cancellationToken)
        => (Method, Call, CancellationToken) = (method, call, cancellationToken);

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
            throw new SharpLinkException(SharpLinkErrorCode.DeadlineExceeded, "Request deadline exceeded.");
        if (recheckAuthentication && Call.Authentication?.IsExpired() == true)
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

    /// <summary>Continues this stage with the supplied request.</summary>
    /// <remarks>The caller must invoke this at most once before its stage completes and return or await the result once.</remarks>
    public ValueTask<TResponse> InvokeAsync(TRequest request)
        => (_owner ?? throw new InvalidOperationException("This Unary continuation is uninitialized."))
            .InvokeNext(_version, _stage, request);
}
