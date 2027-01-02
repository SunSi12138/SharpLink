namespace SharpLink.Abstractions;

internal interface IResponseMetadataWriter
{
    void Write(long generation, bool trailers, SharpLinkMetadata metadata);
}

/// <summary>Immutable server-supplied invocation facts. A copy is safe to retain across awaits or after the handler returns.</summary>
public readonly struct SharpLinkCallContextValue
{
    internal SharpLinkCallContextValue(string? sessionId, SharpLinkAuthenticationContext? authentication,
        SharpLinkMetadata? metadata, RpcDeadline deadline, TimeProvider? clock)
    {
        SessionId = sessionId;
        Authentication = authentication;
        Metadata = metadata?.RequestOnly;
        Deadline = deadline;
        Clock = clock;
    }

    /// <summary>Gets the server session identity, or null for the default client placeholder.</summary>
    public string? SessionId { get; }
    /// <summary>Gets the authenticated connection identity, when present.</summary>
    public SharpLinkAuthenticationContext? Authentication { get; }
    /// <summary>Gets the immutable metadata for this request, when present.</summary>
    public SharpLinkMetadata? Metadata { get; }

    private readonly IResponseMetadataWriter? _writer;
    private readonly long _generation;

    internal SharpLinkCallContextValue(in SharpLinkCallContextValue facts, IResponseMetadataWriter writer, long generation)
    {
        this = facts;
        _writer = writer;
        _generation = generation;
    }

    /// <summary>Sets metadata for a unary or client-streaming response, including an empty acknowledgement.</summary>
    /// <remarks>Call once on the injected server context before the response is sent. Empty metadata emits no bytes.</remarks>
    public void SetResponseHeaders(SharpLinkMetadata metadata) => Write(metadata, trailers: false);

    /// <summary>Sets metadata on the final output stream frame, after the stream identifier.</summary>
    /// <remarks>Call once on the injected server context before the output stream completes.</remarks>
    public void SetResponseTrailers(SharpLinkMetadata metadata) => Write(metadata, trailers: true);

    private void Write(SharpLinkMetadata metadata, bool trailers)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        (_writer ?? throw new InvalidOperationException("This context has no active server response."))
            .Write(_generation, trailers, metadata);
    }

    /// <summary>The remaining lifetime and local scope restriction for an explicitly nested RPC.</summary>
    public SharpLinkParentDeadline ParentDeadline => new(Deadline, Clock);

    internal RpcDeadline Deadline { get; }
    internal TimeProvider? Clock { get; }
}

/// <summary>An optional local limit on a child RPC's lifetime and eligible peer sessions.</summary>
/// <remarks>
/// Pass <see cref="SharpLinkCallContextValue.ParentDeadline"/> to share the remaining budget.
/// A session-bound deadline can be reused on its original session or within the same authenticated
/// subject, tenant and scope set. A mismatched scope can fail with <c>AuthorizationDenied</c>
/// and expired credentials with <c>AuthenticationExpired</c>. These checks are local. The child
/// still needs its own authorization and receives no parent credentials, metadata or cancellation token.
/// The default value imposes no parent limit.
/// </remarks>
public readonly struct SharpLinkParentDeadline
{
    internal SharpLinkParentDeadline(RpcDeadline deadline, TimeProvider? clock)
        => (Deadline, Clock) = (deadline, clock);

    internal RpcDeadline Deadline { get; }
    internal TimeProvider? Clock { get; }
}
