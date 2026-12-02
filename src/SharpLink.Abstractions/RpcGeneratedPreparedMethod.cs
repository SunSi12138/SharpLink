namespace SharpLink.Abstractions;

/// <summary>Pairs complete method facts with the generated execution body.</summary>
public readonly record struct RpcGeneratedPreparedMethod(
    RpcMethodDescriptor Descriptor, RpcGeneratedMethodExecutor Execute)
{
    /// <summary>The generated Unary body accepts an explicit entry deadline and requires no ambient snapshot.</summary>
    public bool CanOmitCallContext { get; init; }
}

/// <summary>Runs an already-selected generated body using the registration's bound Codecs.</summary>
public delegate ValueTask RpcGeneratedMethodExecutor(object service, IRpcGeneratedServerBridge bridge,
    in RpcMethodDescriptor method, long requestId, ReadOnlySequence<byte> arguments, IBufferWriter<byte>? output,
    CancellationToken cancellationToken, in RpcGeneratedEntryDeadline entryDeadline = default);

/// <summary>Checks the receiver's frozen deadline at generated user-code entry when no ambient context is installed.</summary>
public readonly struct RpcGeneratedEntryDeadline
{
    private readonly RpcDeadline _deadline;
    private readonly TimeProvider? _clock;

    internal RpcGeneratedEntryDeadline(RpcDeadline deadline, TimeProvider clock)
        => (_deadline, _clock) = (deadline, clock);

    /// <summary>Throws DeadlineExceeded if decoding consumed the remaining request budget.</summary>
    public void ThrowIfExpired()
    {
        if (_clock is not null && _deadline.IsExpired(_clock))
            throw new SharpLinkException(SharpLinkErrorCode.DeadlineExceeded, "Request deadline exceeded.");
    }
}
