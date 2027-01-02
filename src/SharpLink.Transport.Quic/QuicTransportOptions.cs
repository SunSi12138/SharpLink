namespace SharpLink.Transport.Quic;

/// <summary>Independent parent, session and pending-operation limits for the single-stream mapping.</summary>
public sealed record QuicTransportOptions
{
    /// <summary>Maximum number of physical connections opened on demand per dialer, from 1 to 16.</summary>
    public int DialConnections { get; init; } = 1;

    /// <summary>Maximum physical connections served concurrently by the listener, from 1 to 256.</summary>
    public int ListenConnections { get; init; } = 16;

    /// <summary>Maximum concurrent sessions on each parent. The peer can impose a smaller limit.</summary>
    public int SessionsPerConnection { get; init; } = 64;

    /// <summary>Maximum pending dials or accepted sessions waiting for handoff on this endpoint.</summary>
    /// <remarks>All listener connections share this budget. Each parent may wait with one native stream
    /// before acquiring a slot and constructing a session. Accepting the session returns its slot.</remarks>
    public int PendingSessions { get; init; } = 64;

    /// <summary>Budget for local capacity, TLS establishment and opening the bidirectional stream.</summary>
    public TimeSpan OpenTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Maximum idle period for a physical connection.</summary>
    public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>Optional exclusive private root. The caller keeps it alive until the dialer stops.</summary>
    public X509Certificate2? PrivateRoot { get; init; }

    internal void Validate()
    {
        if (DialConnections is < 1 or > 16) throw new ArgumentOutOfRangeException(nameof(DialConnections));
        if (ListenConnections is < 1 or > 256) throw new ArgumentOutOfRangeException(nameof(ListenConnections));
        if (SessionsPerConnection is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(SessionsPerConnection));
        if (PendingSessions is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(PendingSessions));
        if (OpenTimeout < TimeSpan.FromMilliseconds(1) || OpenTimeout > TimeSpan.FromDays(1))
            throw new ArgumentOutOfRangeException(nameof(OpenTimeout));
        if (IdleTimeout < TimeSpan.FromMilliseconds(1) || IdleTimeout > TimeSpan.FromDays(1))
            throw new ArgumentOutOfRangeException(nameof(IdleTimeout));
    }
}

/// <summary>Creates node-owned QUIC listeners and dialers. Application identity is configured on the node.</summary>
public static class QuicNodeExtensions
{
    /// <summary>Checks native QUIC and TLS availability. No alternate transport is selected automatically.</summary>
    public static bool IsSupported => QuicListener.IsSupported && QuicConnection.IsSupported;

    /// <summary>Registers a UDP listener. The certificate and its private key are caller-owned for the node lifetime.</summary>
    public static SharpLinkNodeBuilder ListenQuic(this SharpLinkNodeBuilder builder, string name, IPEndPoint endpoint,
        X509Certificate2 certificate, QuicTransportOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(certificate);
        options?.Validate();
        var address = new IPEndPoint(endpoint.Address, endpoint.Port);
        return builder.Listen(name, async token =>
            await QuicServerTransportListener.ListenAsync(address, certificate, token, options).ConfigureAwait(false));
    }

    /// <summary>Registers a bounded pool addressed by UDP endpoint. TLS verifies the supplied DNS server name.</summary>
    public static SharpLinkNodeBuilder DialQuic(this SharpLinkNodeBuilder builder, string name, IPEndPoint address,
        string serverName, QuicTransportOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(address);
        ArgumentException.ThrowIfNullOrWhiteSpace(serverName);
        options?.Validate();
        var endpoint = new IPEndPoint(address.Address, address.Port);
        return builder.Dial(name, () => new QuicClientTransportFactory(endpoint, serverName, options));
    }
}
