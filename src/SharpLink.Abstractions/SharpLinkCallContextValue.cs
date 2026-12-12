namespace SharpLink.Abstractions;

/// <summary>Immutable server-supplied invocation facts. A copy is safe to retain across awaits or after the handler returns.</summary>
public readonly struct SharpLinkCallContextValue
{
    internal SharpLinkCallContextValue(string? sessionId, SharpLinkAuthenticationContext? authentication,
        SharpLinkMetadata? metadata, RpcDeadline deadline, TimeProvider? clock)
    {
        SessionId = sessionId;
        Authentication = authentication;
        Metadata = metadata;
        Deadline = deadline;
        Clock = clock;
    }

    /// <summary>Gets the server session identity, or null for the default client placeholder.</summary>
    public string? SessionId { get; }
    /// <summary>Gets the authenticated connection identity, when present.</summary>
    public SharpLinkAuthenticationContext? Authentication { get; }
    /// <summary>Gets the immutable metadata for this request, when present.</summary>
    public SharpLinkMetadata? Metadata { get; }

    /// <summary>Only the remaining lifetime, for an explicitly nested outgoing RPC.</summary>
    public SharpLinkParentDeadline ParentDeadline => new(Deadline, Clock);

    internal RpcDeadline Deadline { get; }
    internal TimeProvider? Clock { get; }
}

/// <summary>An optional local parent deadline. It never carries identity, metadata or a cancellation token.</summary>
/// <remarks>Pass <see cref="SharpLinkCallContextValue.ParentDeadline"/> to a child RPC. The default is independent.</remarks>
public readonly struct SharpLinkParentDeadline
{
    internal SharpLinkParentDeadline(RpcDeadline deadline, TimeProvider? clock)
        => (Deadline, Clock) = (deadline, clock);

    internal RpcDeadline Deadline { get; }
    internal TimeProvider? Clock { get; }
}
