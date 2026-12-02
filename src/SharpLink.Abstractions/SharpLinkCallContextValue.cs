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

    internal RpcDeadline Deadline { get; }
    internal TimeProvider? Clock { get; }
}
