using SharpLink.Runtime;
using SharpLink.Sdk;

namespace SharpLink.Transport.Quic.Tests;

// The controlled arms use one client per prepared session. The
// standard probe still uses one load-balanced client with the requested pool.
internal sealed record ProbeMapping(string Policy, int Rotation)
{
    internal static ProbeMapping? Read() => Environment.GetEnvironmentVariable("SHARPLINK_QUIC_MAPPING")?.Split('/') switch
    {
        null => null,
        ["striped" or "isolated", "0" or "1" or "2"] parts => new(parts[0], int.Parse(parts[1])),
        ["cyclic" or "owned", "0"] parts => new(parts[0], 0),
        _ => throw new ArgumentException("Unknown session assignment.")
    };

    internal bool UsesWorkers => Policy is "cyclic" or "owned";

    // Each successive triplet contains the same three call shapes. Rotate the
    // striped assignment within each triplet and the starting lane between rounds.
    internal int Index(int id, int sessions)
        => UsesWorkers ? id % sessions : (Rotation + id + (Policy == "striped" ? id / 3 : 0)) % 3;

    internal bool Verify(string transport, string[] local, string?[] remote, int[]? workers)
    {
        string?[] routes = new string?[local.Length];
        for (var id = 0; id < remote.Length; id++)
        {
            var lane = Index(Policy == "owned" ? workers![id] : id, local.Length);
            if (remote[id] is not { } session)
                continue;
            if (routes[lane] is null)
            {
                if (transport == "quic" && local[lane].Split('/')[1] != session.Split('/')[1])
                    return false;
                routes[lane] = session;
            }
            else if (routes[lane] != session)
            {
                return false;
            }
        }
        return !routes.Contains(null) && routes.Distinct().Count() == local.Length;
    }
}

internal sealed class ProbeClients(ProbeMapping? mapping, bool dedicated = false) : IAsyncDisposable
{
    private readonly List<ISharpLinkClient> _clients = [];
    private readonly List<RpcProxy<IProbeService>> _proxies = [];
    private int _size;

    // Only the outer workload owns the common factory, including on partial setup.
    private sealed class BorrowedTransport(IClientTransportFactory owner) : IClientTransportFactory
    {
        public ValueTask<ITransportConnection> ConnectAsync(CancellationToken token = default)
            => owner.ConnectAsync(token);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    internal void Build(IClientTransportFactory factory, int sessions, ProbeCredential? credential, ProbeTlsLog? trace,
        int? initialConcurrency = null, SharpLinkPerformanceProfile? batching = null)
    {
        _size = mapping is null && !dedicated ? sessions : 1;
        for (var i = 0; i < sessions / _size; i++)
        {
            var builder = SharpClientBuilder.Create();
            if (batching is { } profile)
                ProbeBatching.Configure(builder, profile);
            if (trace is not null)
                builder.UseLoggerFactory(trace);
            if (credential is not null)
                builder.UseAuthenticator(credential.Client());
            var client = builder.UseTransport(mapping is null && !dedicated ? factory : new BorrowedTransport(factory))
                .UseRequestTimeout(TimeSpan.FromSeconds(15))
                .UseConnectionPool(pool =>
                {
                    pool.MinConnections = pool.MaxConnections = _size;
                    if (initialConcurrency is { } limit)
                        pool.MaxConcurrentInitialConnections = limit;
                }).Build();
            _clients.Add(client);
            _proxies.Add(client.CreateProxy<IProbeService>(new RpcProxyOptions { BalancePreparedEndpoints = true }));
        }
    }

    internal ProbeBatching CaptureBatching(SharpLinkPerformanceProfile profile)
        => ProbeBatching.Capture(_clients.Single(), profile);

    internal int ReadyCount => _clients.Sum(c => c.GetReadinessSnapshot().ReadyConnections);

    internal async Task ConnectAsync(CancellationToken token)
    {
        // Dial in order. The ith connection in the observed factory then belongs
        // to the ith client for both mapping arms, even if preparation overlaps.
        foreach (var client in _clients)
        {
            await client.ConnectAsync(token);
            var ready = await client.WaitForReadinessAsync(1, token);
            if (ready.ReadyConnections != _size)
                throw new InvalidDataException("Incomplete fixed session pool.");
        }
    }

    internal async Task PrepareAsync(CancellationToken token)
    {
        foreach (var proxy in _proxies)
            await proxy.PrepareAsync(TimeSpan.FromSeconds(15), token);
    }

    internal IProbeService Select(int id) => dedicated
        ? SelectLane((id + id / 3) % _proxies.Count) // Stripe the serial warmup across methods and lanes.
        : _proxies[mapping?.Index(id, _proxies.Count) ?? 0].Service;

    internal IProbeService SelectLane(int lane) => _proxies[lane].Service;

    internal Task StopAsync(CancellationToken token) => Task.WhenAll(_clients.Select(async c => await c.StopAsync(token)));

    public async ValueTask DisposeAsync()
        => await Task.WhenAll(_clients.Select(async c => await c.DisposeAsync()));
}
