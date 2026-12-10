namespace SharpLink.Abstractions;

/// <summary>Pairs complete method facts with the generated execution body.</summary>
public readonly record struct RpcGeneratedPreparedMethod(
    RpcMethodDescriptor Descriptor, RpcGeneratedMethodExecutor Execute)
{
    /// <summary>The generated Unary body accepts an explicit entry deadline and requires no ambient snapshot.</summary>
    public bool CanOmitCallContext { get; init; }
    /// <summary>The generated body reads immutable invocation facts by value.</summary>
    public bool UsesCallContextValue { get; init; }
    /// <summary>The generated Unary body can run the instance-wide typed chain.</summary>
    public bool SupportsUnaryInterception { get; init; }
}

/// <summary>Runs an already-selected generated body using the registration's bound Codecs.</summary>
public delegate ValueTask RpcGeneratedMethodExecutor(object service, IRpcGeneratedServerBridge bridge,
    in RpcMethodDescriptor method, long requestId, ReadOnlySequence<byte> arguments, IBufferWriter<byte>? output,
    CancellationToken cancellationToken, in RpcGeneratedEntryDeadline entryDeadline = default);

/// <summary>Checks the receiver's frozen deadline at generated user-code entry when no ambient context is installed.</summary>
public readonly struct RpcGeneratedEntryDeadline
{
    private readonly SharpLinkCallContextValue _value;
    internal RpcGeneratedUnaryInterceptors? TypedInterceptors { get; }

    internal RpcGeneratedEntryDeadline(RpcDeadline deadline, TimeProvider clock)
        : this(new SharpLinkCallContextValue(null, null, null, deadline, clock)) { }

    internal RpcGeneratedEntryDeadline(in SharpLinkCallContextValue value, RpcGeneratedUnaryInterceptors? interceptors = null)
        => (_value, TypedInterceptors) = (value, interceptors);

    internal RpcGeneratedEntryDeadline WithTypedInterceptors(RpcGeneratedUnaryInterceptors? interceptors)
        => new(in _value, interceptors);

    /// <summary>Whether this invocation captured an instance-wide typed interceptor chain.</summary>
    public bool HasTypedInterceptors => TypedInterceptors is not null;

    internal SharpLinkAuthenticationContext? Authentication => _value.Authentication;

    /// <summary>Supplies the value parameter from this invocation, including from the middleware scope when one exists.</summary>
    public SharpLinkCallContextValue GetCallContextValue()
    {
        if (_value.SessionId is not null)
            return _value;
        var snapshot = SharpLinkCallContext.Current ??
            throw new InvalidOperationException("The server did not supply a call context.");
        return new SharpLinkCallContextValue(snapshot.SessionId, snapshot.Authentication, snapshot.Metadata,
            snapshot.LocalRpcDeadline, snapshot.DeadlineTimeProvider);
    }

    /// <summary>Throws DeadlineExceeded if decoding consumed the remaining request budget.</summary>
    public void ThrowIfExpired()
    {
        if (_value.Clock is { } clock && _value.Deadline.IsExpired(clock))
            throw new SharpLinkException(SharpLinkErrorCode.DeadlineExceeded, "Request deadline exceeded.");
    }
}
