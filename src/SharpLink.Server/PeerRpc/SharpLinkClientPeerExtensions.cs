using SharpLink.Server;

namespace SharpLink.Client;

/// <summary>Enables explicit reverse-call services on an outbound SharpLink connection.</summary>
public static class SharpLinkClientPeerExtensions
{
    /// <summary>
    /// Stops a built-in dialer after draining accepted calls and streams in both directions.
    /// Connections without negotiated Peer RPC drain outbound calls only.
    /// </summary>
    /// <remarks>
    /// The first stop request sets one finite grace period for all connections. Zero requests
    /// immediate shutdown. Expiry forces disconnection. Cancellation only stops this caller
    /// waiting for the shared shutdown operation.
    /// </remarks>
    public static ValueTask StopPeerGracefullyAsync(this ISharpLinkClient client, TimeSpan gracefulTimeout,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentOutOfRangeException.ThrowIfLessThan(gracefulTimeout, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(gracefulTimeout, TimeSpan.FromMilliseconds(uint.MaxValue - 1));
        return client is SharpLinkClient dialer
            ? dialer.StopWithGraceAsync(gracefulTimeout, cancellationToken)
            : throw new NotSupportedException("This client does not support peer shutdown.");
    }

    /// <summary>
    /// Exposes this caller-owned instance to connected listeners that negotiate Peer RPC.
    /// No other generated services are exposed. Configure a peer authenticator to require
    /// independent application credentials from the listener.
    /// </summary>
    public static SharpLinkClientBuilder AddService<TContract>(this SharpLinkClientBuilder builder, TContract instance)
        where TContract : class, IService
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(instance);
        builder.ConfigurePeerHost<ClientPeerHost>(host => host.Add(instance));
        return builder;
    }

    /// <summary>Requires the listener to authenticate before any reverse call can be dispatched.</summary>
    public static SharpLinkClientBuilder UsePeerAuthenticator(
        this SharpLinkClientBuilder builder, ISharpLinkServerAuthenticator authenticator)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(authenticator);
        builder.ConfigurePeerHost<ClientPeerHost>(host => host.Authenticator = authenticator);
        return builder;
    }

    /// <summary>
    /// Controls whether calls made through this dialer inside a reverse handler inherit
    /// its remaining deadline. Enabled by default. This setting alone does not enable
    /// Peer RPC or expose services. Cancellation and metadata stay explicit.
    /// </summary>
    public static SharpLinkClientBuilder UsePeerDeadlinePropagation(this SharpLinkClientBuilder builder, bool enabled)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.ConfigurePeerHost<ClientPeerHost>(host => host.PropagateDeadlines = enabled);
        return builder;
    }

    /// <summary>Applies admission rules to inbound reverse calls on each physical connection.</summary>
    public static SharpLinkClientBuilder UsePeerAdmissionControl(
        this SharpLinkClientBuilder builder, Action<SharpLinkAdmissionControlOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);
        builder.ConfigurePeerHost<ClientPeerHost>(host => host.Admission = configure);
        return builder;
    }

    /// <summary>
    /// Bounds reverse calls across this dialer's connections by the reverse handshake's
    /// authenticated subject and tenant. Anonymous connections count separately.
    /// </summary>
    /// <param name="builder">The dialer exposing the reverse service.</param>
    /// <param name="maxConcurrentCallsPerPeer">Maximum concurrent requests per identity.</param>
    /// <param name="maxActivePeers">Maximum identities with active requests at the same time.</param>
    public static SharpLinkClientBuilder UsePeerInboundConcurrency(
        this SharpLinkClientBuilder builder, int maxConcurrentCallsPerPeer, int maxActivePeers = 1024)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var concurrency = new PeerInboundConcurrency(maxConcurrentCallsPerPeer, maxActivePeers);
        builder.ConfigurePeerHost<ClientPeerHost>(host => host.InboundConcurrency = concurrency);
        return builder;
    }

    /// <summary>Adds an interceptor to the reverse-call service pipeline.</summary>
    public static SharpLinkClientBuilder AddPeerInterceptor(
        this SharpLinkClientBuilder builder, ISharpLinkInterceptor interceptor)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(interceptor);
        return builder.AddPeerInterceptor(SharpLinkInterceptorRegistration.Around(interceptor));
    }

    /// <summary>Adds a typed or open registration to the inbound reverse service pipeline only.</summary>
    public static SharpLinkClientBuilder AddPeerInterceptor(
        this SharpLinkClientBuilder builder, SharpLinkInterceptorRegistration registration)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(registration);
        builder.ConfigurePeerHost<ClientPeerHost>(host => host.Interceptors.Add(registration));
        return builder;
    }
}

internal sealed class ClientPeerHost : IClientPeerHost
{
    private readonly Dictionary<Type, Registration> _services = [];
    internal ISharpLinkServerAuthenticator? Authenticator { get; set; }
    public bool HasServices => _services.Count != 0;
    public bool PropagateDeadlines { get; internal set; } = true;
    internal PeerInboundConcurrency? InboundConcurrency { get; set; }
    internal Action<SharpLinkAdmissionControlOptions>? Admission { get; set; }
    internal List<SharpLinkInterceptorRegistration> Interceptors { get; } = [];

    internal void Add<T>(T instance) where T : class, IService
        => _services.Add(typeof(T), new Registration(static client => client.GetLocalContract<T>(),
            server => server.ReplaceService(instance)));

    public ContractBind[] Describe(ISharpLinkClient client)
        => _services.Values.Select(service =>
        {
            var contract = service.Resolve(client);
            return new ContractBind(contract.ContractId, contract.Hash, default);
        }).OrderBy(static item => item.Contract).ToArray();

    public async Task ServeAsync(ReversePeerTransport transport, FixedGeneratedManifestSource manifests,
        ILoggerFactory loggerFactory, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var builder = SharpLinkServerBuilder.Create()
            .UseTransport(new ReverseListener(transport))
            .UseGeneratedManifestSource(manifests)
            .UseLoggerFactory(loggerFactory)
            .DisableAutomaticServiceRegistration()
            .UseTimeProvider(transport.Physical.RuntimeContext.TimeProvider)
            .UseRuntime(transport.Physical.RuntimeContext.ConfigurePeerRuntime)
            .UseProtocol(transport.ConfigureProtocol);
        if (Authenticator is not null)
            builder.UseAuthenticator(Authenticator).RequireAuthentication();
        if (Admission is not null)
            builder.UseAdmissionControl(Admission);
        foreach (var interceptor in Interceptors)
            builder.AddInterceptor(interceptor);
        foreach (var service in _services.Values)
            service.Register(builder);

        await using var server = builder.Build();
        ((SharpLinkServer)server).ReverseInboundConcurrency = InboundConcurrency;
        ((SharpLinkServer)server).TelemetryTransportRole = transport.Physical.TransportRole;
        await server.StartAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await server.WaitForShutdownAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await server.StopAsync(TimeSpan.Zero).ConfigureAwait(false);
        }
    }

    private sealed record Registration(
        Func<ISharpLinkClient, RpcLocalContract> Resolve, Action<SharpLinkServerBuilder> Register);

    // No endpoint is bound. This listener can only return the already authenticated
    // transport's logical reverse direction once, and never accepts a second socket.
    private sealed class ReverseListener(ReversePeerTransport transport) : IServerTransportListener
    {
        private int _accepted;
        public EndPoint? LocalEndPoint => transport.LocalEndPoint;
        public async ValueTask<ITransportConnection> AcceptAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Interlocked.Exchange(ref _accepted, 1) == 0)
                return transport;
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            throw new InvalidOperationException("A peer listener accepts only one physical session.");
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
