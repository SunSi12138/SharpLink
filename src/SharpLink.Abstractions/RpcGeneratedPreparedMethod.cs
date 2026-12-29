namespace SharpLink.Abstractions.Generated;

/// <summary>Pairs complete method facts with the generated execution body.</summary>
public readonly record struct RpcGeneratedPreparedMethod(
    RpcMethodDescriptor Descriptor, RpcGeneratedMethodExecutor Execute)
{
    /// <summary>The generated Unary body accepts an explicit entry deadline and requires no allocated snapshot.</summary>
    public bool CanOmitCallContext { get; init; }
    /// <summary>The generated body reads immutable invocation facts by value.</summary>
    public bool UsesCallContextValue { get; init; }
    /// <summary>The generated body can run the instance-wide typed chain for this RPC shape.</summary>
    public bool SupportsUnaryInterception { get; init; }
}

/// <summary>Runs an already-selected generated body using the registration's bound Codecs.</summary>
public delegate ValueTask RpcGeneratedMethodExecutor(object service, IRpcGeneratedServerBridge bridge,
    in RpcMethodDescriptor method, long requestId, ReadOnlySequence<byte> arguments, IBufferWriter<byte>? output,
    CancellationToken cancellationToken, in RpcGeneratedEntryDeadline entryDeadline = default);

// Transport endpoint access can throw. Keep the immutable facts captured by the
// dispatch setup owner alongside the exact registration generation it selected.
internal readonly record struct RpcServerInterceptorSnapshot(RpcGeneratedUnaryInterceptors? Chain,
    long RequestId, System.Net.EndPoint? LocalEndPoint, System.Net.EndPoint? RemoteEndPoint);

/// <summary>Checks the receiver's frozen deadline at generated user-code entry independent of the calling thread.</summary>
public readonly struct RpcGeneratedEntryDeadline
{
    private readonly SharpLinkCallContextValue _value;

    /// <summary>Explicit call snapshot for snapshot injection and streaming execution, when required.</summary>
    public SharpLinkCallContextSnapshot? Snapshot { get; }
    internal RpcServerInterceptorSnapshot Interception { get; }
    internal RpcGeneratedUnaryInterceptors? TypedInterceptors => Interception.Chain;

    internal RpcGeneratedEntryDeadline(RpcDeadline deadline, TimeProvider clock)
        : this(new SharpLinkCallContextValue(null, null, null, deadline, clock)) { }

    internal RpcGeneratedEntryDeadline(in SharpLinkCallContextValue value, RpcServerInterceptorSnapshot interceptors = default,
        SharpLinkCallContextSnapshot? snapshot = null)
        => (_value, Interception, Snapshot) = (value, interceptors, snapshot);

    internal RpcGeneratedEntryDeadline(SharpLinkCallContextSnapshot snapshot, RpcServerInterceptorSnapshot interceptors)
        : this(snapshot.Call, interceptors, snapshot) { }

    internal RpcGeneratedEntryDeadline WithResponseWriter(IResponseMetadataWriter writer, long generation)
        => new(new SharpLinkCallContextValue(in _value, writer, generation), Interception, Snapshot);

    internal RpcGeneratedEntryDeadline WithTypedInterceptors(RpcServerInterceptorSnapshot interceptors)
        => new(in _value, interceptors, Snapshot);

    /// <summary>Whether this invocation captured an instance-wide typed interceptor chain.</summary>
    public bool HasTypedInterceptors => TypedInterceptors is not null;

    /// <summary>Whether a whole-call interceptor may run for this RPC shape.</summary>
    public bool HasTypedCallInterceptors(in RpcMethodDescriptor method)
        => TypedInterceptors is { } chain && chain.HasCallInterceptors(in method);

    /// <summary>Whether a stage in the captured generation matches the projected request and result types.</summary>
    public bool HasTypedCallInterceptors<TRequest, TResponse>(in RpcMethodDescriptor method)
        => TypedInterceptors is { } chain && chain.HasCallInterceptors<TRequest, TResponse>(in method);

    internal SharpLinkUnaryCallContext CreateInterceptorContext(in RpcMethodDescriptor method,
        CancellationToken cancellationToken)
        => new(method, GetCallContextValue(), cancellationToken, Interception.RequestId,
            Interception.LocalEndPoint, Interception.RemoteEndPoint);

    /// <summary>Applies the captured request-item configuration at the generated handler boundary.</summary>
    public IAsyncEnumerable<T> InterceptRequestMessages<T>(IAsyncEnumerable<T> source, in RpcMethodDescriptor method,
        CancellationToken cancellationToken, bool payloadNullable)
        => TypedInterceptors is { HasRequestMessages: true } chain
            ? chain.InterceptRequestMessages(source,
                CreateInterceptorContext(in method, cancellationToken), payloadNullable)
            : source;

    /// <summary>Applies the captured response-item configuration before the original send pump.</summary>
    public IAsyncEnumerable<T> InterceptResponseMessages<T>(IAsyncEnumerable<T> source, in RpcMethodDescriptor method,
        CancellationToken cancellationToken)
        => TypedInterceptors is { HasResponseMessages: true } chain
            ? chain.InterceptResponseMessages(source, CreateInterceptorContext(in method, cancellationToken))
            : source;

    /// <summary>Pumps the intercepted result using the original generated writer and stream owner.</summary>
    public async ValueTask PumpInterceptedOutputAsync<T>(ValueTask<IAsyncEnumerable<T>> pending,
        IRpcGeneratedServerBridge bridge, long requestId, IRpcCodec<T> codec, RpcMethodDescriptor method,
        CancellationToken cancellationToken)
    {
        var source = await pending.ConfigureAwait(false) ??
            throw new SharpLinkException(SharpLinkErrorCode.Internal, "An intercepted RPC output stream was null.");
        var stream = InterceptResponseMessages(source, in method, cancellationToken);
        await bridge.PumpOutboundStreamAsync(requestId, 0, stream, codec, method, cancellationToken, Snapshot).ConfigureAwait(false);
    }

    internal bool AuthenticationExpired => _value.Authentication?.IsExpiredOn(_value.Clock) == true;

    /// <summary>Supplies the value parameter from this invocation, including from the middleware scope when one exists.</summary>
    public SharpLinkCallContextValue GetCallContextValue()
    {
        if (_value.SessionId is not null)
            return _value;
        throw new InvalidOperationException("The server did not supply a call context.");
    }

    /// <summary>Throws DeadlineExceeded if decoding consumed the remaining request budget.</summary>
    public void ThrowIfExpired()
    {
        if (_value.Clock is { } clock && _value.Deadline.IsExpired(clock))
            throw new SharpLinkException(SharpLinkErrorCode.DeadlineExceeded, "Request deadline exceeded.");
    }
}
