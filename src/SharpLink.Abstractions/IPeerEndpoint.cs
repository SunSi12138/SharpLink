namespace SharpLink.Abstractions;

/// <summary>
/// Addresses one authenticated peer on a listener. New calls select among that
/// peer's eligible connections. Existing calls and streams stay on their original session.
/// </summary>
public interface IPeerEndpoint
{
    /// <summary>Gets the exact authenticated subject.</summary>
    string PeerId { get; }

    /// <summary>Gets the exact tenant. Null selects identities without a tenant only.</summary>
    string? TenantId { get; }

    /// <summary>Gets the additional scope required on each selected identity, if any.</summary>
    string? RequiredScope { get; }

    /// <summary>Selects one eligible physical session for operations that require affinity.</summary>
    bool TryGetSession(out IPeerSession? session);

    /// <summary>Creates a generated proxy that selects a session once per call, including a streaming call.</summary>
    /// <remarks>Calls fail with Unavailable when the endpoint has no eligible session.</remarks>
    TContract GetProxy<TContract>() where TContract : IService;
}
