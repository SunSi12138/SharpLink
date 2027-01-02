namespace SharpLink;

/// <summary>Limits per node and per negotiated session. All byte counts include queued data.</summary>
public sealed record NodeLimits
{
    /// <summary>Maximum active and negotiating sessions.</summary>
    public int MaxSessions { get; init; } = 256;
    /// <summary>
    /// Extra sessions permitted per target registration during a replacement, within MaxSessions.
    /// Zero disables overlapping warm-up. By default only the node-wide limit applies.
    /// </summary>
    public int MaxTargetSurgeSessions { get; init; } = int.MaxValue;
    /// <summary>Maximum simultaneous connection attempts.</summary>
    public int MaxHandshakes { get; init; } = 32;
    /// <summary>Maximum simultaneous business executions.</summary>
    public int MaxCalls { get; init; } = 1024;
    /// <summary>Concurrent execution limit shared by all generations of one contract.</summary>
    public int MaxCallsPerContract { get; init; } = 256;
    /// <summary>Maximum active executions of one method across all sessions.</summary>
    public int MaxCallsPerMethod { get; init; } = 256;
    /// <summary>Maximum waiting calls. Zero rejects over-capacity calls immediately.</summary>
    public int MaxQueuedCalls { get; init; }
    /// <summary>Concurrent execution limit per tenant, subject and contract.</summary>
    public int MaxCallsPerIdentity { get; init; } = 64;
    /// <summary>Maximum method routes per session.</summary>
    public int MaxRoutes { get; init; } = 4096;
    /// <summary>Maximum encoded discovery list, independent of single-contract schema reads.</summary>
    public int MaxSchemaListBytes { get; init; } = 1024 * 1024;
    /// <summary>Maximum wire body in bytes.</summary>
    public int MaxPayloadBytes { get; init; } = 1024 * 1024;
    /// <summary>Maximum bytes retained by incoming stream items.</summary>
    public int ReceiveBytes { get; init; } = 4 * 1024 * 1024;
    /// <summary>Maximum simultaneous business payload decoders across the node.</summary>
    public int MaxDecoders { get; init; } = 32;
    /// <summary>Maximum compressed bytes held by queued requests, replies, buffered stream items and active decoders.</summary>
    public int MaxCompressedBytes { get; init; } = 16 * 1024 * 1024;
    /// <summary>Maximum expanded output bytes reserved by active decoders.</summary>
    public int MaxExpandedBytes { get; init; } = 32 * 1024 * 1024;
    /// <summary>Maximum resident bytes in the session writer.</summary>
    public int SendBytes { get; init; } = 4 * 1024 * 1024;
    /// <summary>Bytes reserved for control progress.</summary>
    public int ControlReserve { get; init; } = 64 * 1024;
    /// <summary>Bytes reserved for responses.</summary>
    public int ResponseReserve { get; init; } = 128 * 1024;
    /// <summary>Maximum time a single transport flush may block before the session is closed.</summary>
    public TimeSpan SendTimeout { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>Maximum time to establish a session.</summary>
    public TimeSpan HandshakeTimeout { get; init; } = TimeSpan.FromSeconds(10);
    /// <summary>Upper bound on a logical call including preparation.</summary>
    public TimeSpan CallTimeout { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>Attempt limit for explicitly idempotent unary methods.</summary>
    public int MaxIdempotentAttempts { get; init; } = 1;

    internal void Validate()
    {
        if (MaxSessions < 1 || MaxTargetSurgeSessions < 0 || MaxHandshakes < 1 || MaxCalls < 1 || MaxCallsPerIdentity < 1 ||
            MaxSchemaListBytes < 1 || MaxQueuedCalls < 0 || MaxCallsPerMethod < 1 || MaxCallsPerContract < 1 || MaxRoutes is < 1 or > 0xFFFFFF || MaxPayloadBytes < 256 ||
            MaxDecoders < 1 || MaxCompressedBytes < 1 || MaxExpandedBytes < 1 ||
            ReceiveBytes < MaxPayloadBytes || ControlReserve < 64 || ResponseReserve < 64 ||
            (long)ControlReserve + ResponseReserve + 64 > SendBytes ||
            SendTimeout <= TimeSpan.Zero || SendTimeout > TimeSpan.FromDays(1) ||
            HandshakeTimeout <= TimeSpan.Zero || HandshakeTimeout > TimeSpan.FromDays(1) ||
            CallTimeout <= TimeSpan.Zero || CallTimeout > TimeSpan.FromDays(1) ||
            MaxIdempotentAttempts is < 1 or > 10)
            throw new ArgumentOutOfRangeException(nameof(NodeLimits));
    }
}

internal sealed record NodeEndpoint(string Name,
    Func<CancellationToken, ValueTask<IServerTransportListener>>? Listen,
    Func<IClientTransportFactory>? Dial,
    ISharpLinkServerAuthenticator? Verifier = null,
    ISharpLinkClientAuthenticator? Credentials = null,
    bool Anonymous = false, bool Discoverable = false, bool Portable = false, bool OutboundOnly = false, Type[]? RequiredContracts = null,
    Func<PeerSession, RpcPromotionOffer, CancellationToken, ValueTask<RpcRollout?>>? Approve = null);

/// <summary>Constructs one independent node. No listener is opened until StartAsync.</summary>
public sealed class SharpLinkNodeBuilder
{
    private readonly List<NodeEndpoint> _endpoints = [];
    private readonly HashSet<string> _discovery = [];
    private readonly HashSet<string> _anonymous = [];
    private readonly HashSet<string> _outboundOnly = [];

    /// <summary>Forbids inbound business requests and announcements of local services on these transports.</summary>
    public SharpLinkNodeBuilder OutboundOnly(params string[] endpoints)
    {
        foreach (var name in endpoints) _outboundOnly.Add(name);
        return this;
    }

    private readonly HashSet<string> _portable = [];
    private readonly Dictionary<string, Func<PeerSession, RpcPromotionOffer, CancellationToken, ValueTask<RpcRollout?>>> _approvals = [];

    /// <summary>Allows authenticated peers to propose a joint promotion. The callback must return an approved local staged registration.</summary>
    public SharpLinkNodeBuilder AllowCoordinatedPromotion(string endpoint,
        Func<PeerSession, RpcPromotionOffer, CancellationToken, ValueTask<RpcRollout?>> approve)
    {
        ArgumentNullException.ThrowIfNull(approve);
        _approvals.Add(endpoint, approve);
        return this;
    }

    private readonly Dictionary<string, HashSet<Type>> _required = [];
    private ISharpLinkGeneratedAssemblyManifest[]? _source;

    /// <summary>Limits the private runtime to the supplied snapshot of generated manifests.</summary>
    public SharpLinkNodeBuilder UseGeneratedManifests(IEnumerable<ISharpLinkGeneratedAssemblyManifest> manifests)
    {
        ArgumentNullException.ThrowIfNull(manifests);
        _source = manifests.ToArray();
        _privateRuntime = true;
        return this;
    }

    /// <summary>Requires proof of a portable wire schema for every route in both directions.</summary>
    public SharpLinkNodeBuilder RequirePortableWireProfile(params string[] endpoints)
    {
        foreach (var name in endpoints) _portable.Add(name);
        return this;
    }

    /// <summary>Requires successful binding of a remote contract before this endpoint publishes a session.</summary>
    public SharpLinkNodeBuilder RequireContract<T>(string endpoint) where T : class
    {
        if (!_required.TryGetValue(endpoint, out var types)) _required.Add(endpoint, types = []);
        types.Add(typeof(T));
        return this;
    }

    /// <summary>Sends credentials. Without a verifier or explicit anonymous policy, callbacks are disabled.</summary>
    public SharpLinkNodeBuilder UseCredentials(string endpoint, ISharpLinkClientAuthenticator credentials)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        var current = _identity.GetValueOrDefault(endpoint);
        if (current.Send != null) throw new InvalidOperationException("Duplicate credential provider.");
        _identity[endpoint] = (current.Verify, credentials);
        return this;
    }

    /// <summary>Enables authorized schema discovery on the named endpoints.</summary>
    public SharpLinkNodeBuilder AllowDiscovery(params string[] endpoints)
    {
        foreach (var name in endpoints) _discovery.Add(name);
        return this;
    }
    private readonly Dictionary<string, (ISharpLinkServerAuthenticator? Verify, ISharpLinkClientAuthenticator? Send)> _identity = [];
    private readonly List<Func<PeerSession, ValueTask>> _observers = [];
    private readonly SharpLinkRuntimeContextBuilder _runtime = new();
    private SharpLinkRuntimeContext? _shared;
    private IServiceProvider? _services;
    private NodeLimits _limits = new();
    private bool _privateRuntime;

    /// <summary>Configures a TCP listener with optional TLS.</summary>
    public SharpLinkNodeBuilder ListenTcp(string name, IPAddress address, int port, SslServerAuthenticationOptions? tls = null)
    {
        var endpoint = new IPEndPoint(address, port);
        var snapshot = TlsAuthenticationOptionsSnapshot.Clone(tls);
        return Listen(name, _ => ValueTask.FromResult<IServerTransportListener>(
            new SocketServerTransportListener(endpoint, tlsOptions: snapshot)));
    }

    /// <summary>Configures an outbound TCP connection with optional TLS.</summary>
    public SharpLinkNodeBuilder DialTcp(string name, string host, int port, SslClientAuthenticationOptions? tls = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(port, 1);
        EndPoint endpoint = IPAddress.TryParse(host, out var ip) ? new IPEndPoint(ip, port) : new DnsEndPoint(host, port);
        var snapshot = TlsAuthenticationOptionsSnapshot.Clone(tls, host);
        return Dial(name, () => new SocketClientTransportFactory(endpoint, tlsOptions: snapshot));
    }

    /// <summary>Configures a Unix domain socket listener.</summary>
    public SharpLinkNodeBuilder ListenUnix(string name, string path)
        => Listen(name, _ => ValueTask.FromResult<IServerTransportListener>(
            new SocketServerTransportListener(new UnixDomainSocketEndPoint(path))));

    /// <summary>Configures a Unix domain socket dialer.</summary>
    public SharpLinkNodeBuilder DialUnix(string name, string path)
        => Dial(name, () => new SocketClientTransportFactory(new UnixDomainSocketEndPoint(path)));

    /// <summary>Configures a current-user named pipe listener.</summary>
    public SharpLinkNodeBuilder ListenPipe(string name, string pipeName)
        => Listen(name, _ => ValueTask.FromResult<IServerTransportListener>(new NamedPipeServerTransportListener(pipeName)));

    /// <summary>Configures a local named pipe dialer.</summary>
    public SharpLinkNodeBuilder DialPipe(string name, string pipeName)
        => Dial(name, () => new NamedPipeClientTransportFactory(pipeName));

    /// <summary>Transfers ownership of each returned listener to this node.</summary>
    public SharpLinkNodeBuilder Listen(string name, Func<CancellationToken, ValueTask<IServerTransportListener>> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        _endpoints.Add(new(name, factory, null));
        return this;
    }

    /// <summary>Transfers ownership of the returned factory to this node.</summary>
    public SharpLinkNodeBuilder Dial(string name, Func<IClientTransportFactory> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        _endpoints.Add(new(name, null, factory));
        return this;
    }

    /// <summary>Declares an endpoint served by an external gateway adapter.</summary>
    public SharpLinkNodeBuilder Gateway(string name)
    {
        _endpoints.Add(new(name, null, null));
        return this;
    }

    /// <summary>Explicitly permit peers without credentials on the named endpoints.</summary>
    public SharpLinkNodeBuilder AllowAnonymous(params string[] endpoints)
    {
        foreach (var name in endpoints)
        {
            if (_identity.GetValueOrDefault(name).Verify != null)
                throw new InvalidOperationException("Anonymous access conflicts with authentication.");
            _anonymous.Add(name);
            _identity.TryAdd(name, default);
        }
        return this;
    }

    /// <summary>Authenticate the remote peer. Both authenticators are application owned.</summary>
    public SharpLinkNodeBuilder Authenticate(string endpoint, ISharpLinkServerAuthenticator verifier,
        ISharpLinkClientAuthenticator? credentials = null)
    {
        ArgumentNullException.ThrowIfNull(verifier);
        var current = _identity.GetValueOrDefault(endpoint);
        if (_anonymous.Contains(endpoint) || current.Verify != null || credentials != null && current.Send != null)
            throw new InvalidOperationException("Duplicate authentication provider.");
        _identity[endpoint] = (verifier, credentials ?? current.Send);
        return this;
    }

    /// <summary>Registers an asynchronous observer of newly published sessions.</summary>
    public SharpLinkNodeBuilder OnPeerConnected(Func<PeerSession, ValueTask> observer)
    {
        ArgumentNullException.ThrowIfNull(observer);
        _observers.Add(observer);
        return this;
    }

    /// <summary>Borrows a standalone runtime for the entire node lifetime.</summary>
    public SharpLinkNodeBuilder UseRuntimeContext(SharpLinkRuntimeContext context)
    {
        if (_shared != null) throw new InvalidOperationException("A shared context was already configured.");
        _shared = context ?? throw new ArgumentNullException(nameof(context));
        return this;
    }

    /// <summary>Configures a private runtime owned by the node.</summary>
    public SharpLinkNodeBuilder ConfigureRuntime(Action<SharpLinkRuntimeContextBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        configure(_runtime);
        _privateRuntime = true;
        return this;
    }

    /// <summary>Borrows the root dependency provider for service activation.</summary>
    public SharpLinkNodeBuilder UseServiceProvider(IServiceProvider services)
    {
        _services = services ?? throw new ArgumentNullException(nameof(services));
        return this;
    }

    /// <summary>Configures immutable capacity and timeout limits.</summary>
    public SharpLinkNodeBuilder UseLimits(NodeLimits limits)
    {
        _limits = limits ?? throw new ArgumentNullException(nameof(limits));
        return this;
    }

    /// <summary>Validates endpoint policy and obtains a context lease without binding ports.</summary>
    public SharpLinkNode Build()
    {
        _limits.Validate();
        var endpoints = new Dictionary<string, NodeEndpoint>(StringComparer.Ordinal);
        foreach (var item in _endpoints)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(item.Name);
            if (!_identity.TryGetValue(item.Name, out var policy))
                throw new InvalidOperationException($"Call Authenticate or AllowAnonymous for '{item.Name}'.");
            endpoints.Add(item.Name, item with
            {
                Anonymous = _anonymous.Contains(item.Name),
                OutboundOnly = _outboundOnly.Contains(item.Name) || policy.Verify == null && !_anonymous.Contains(item.Name),
                Verifier = policy.Verify,
                Credentials = policy.Send,
                Discoverable = _discovery.Contains(item.Name),
                Portable = _portable.Contains(item.Name),
                Approve = _approvals.GetValueOrDefault(item.Name),
                RequiredContracts = _required.GetValueOrDefault(item.Name)?.ToArray()
            });
        }
        if (_approvals.Keys.Any(name => !_identity.TryGetValue(name, out var settings) || settings.Verify == null))
            throw new InvalidOperationException("Coordinated promotion requires explicit peer authentication.");
        if (_portable.Concat(_required.Keys).Concat(_approvals.Keys).Concat(_outboundOnly).Any(name => !endpoints.TryGetValue(name, out var endpoint) ||
            endpoint is { Dial: null, Listen: null }))
            throw new InvalidOperationException("Negotiation requires a named transport endpoint.");
        if (!_discovery.IsSubsetOf(endpoints.Keys) || endpoints.Count != _identity.Count) throw new InvalidOperationException("Unknown endpoint identity policy.");
        if (_shared != null && _privateRuntime) throw new InvalidOperationException("Configure the shared context on its owner.");
        var context = _shared ?? (_source == null ? _runtime.Build() : _runtime.Build(_source));
        try
        {
            var manifests = context.GetSharedPlan().GeneratedManifests;
            context.AcquireEndpoint();
            try
            {
                return new(context, _shared == null, manifests, endpoints,
                    _limits, _services, [.. _observers]);
            }
            catch { context.ReleaseEndpoint(); throw; }
        }
        catch
        {
            if (_shared == null) context.Dispose();
            throw;
        }
    }
}
