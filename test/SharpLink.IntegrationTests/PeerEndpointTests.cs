using System.Threading.Channels;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed class PeerEndpointTests
{
    [Test]
    public Task ReusableProxySelectsPerCallWithinExactSubjectTenantAndScope()
        => WithListenerAsync(async (pool, ct) =>
        {
            var endpoint = pool.Peers.GetEndpoint("worker", "north", "report");
            var proxy = endpoint.GetProxy<IPeerPoolProbe>();
            Require(endpoint.PeerId == "worker" && endpoint.TenantId == "north" && endpoint.RequiredScope == "report");
            await UnavailableAsync(proxy, ct);
            var first = await pool.AddAsync(1, ct);
            await pool.AddAsync(3, ct); // same subject, other tenant
            await pool.AddAsync(4, ct); // same tenant and subject, other scope
            await pool.AddAsync(5, ct); // other subject
            var second = await pool.AddAsync(2, ct);

            Require(!pool.Peers.GetEndpoint("worker").TryGetSession(out _));
            Require(!pool.Peers.GetEndpoint("Worker", "north").TryGetSession(out _));
            Require(!pool.Peers.GetEndpoint("worker", "North").TryGetSession(out _));
            Require(!pool.Peers.GetEndpoint("worker", "north", "Report").TryGetSession(out _));
            var noTenant = await pool.AddAsync(6, ct);
            Require(pool.Peers.GetEndpoint("worker").TryGetSession(out var selected) && selected == noTenant.Session);
            Require(await pool.Peers.GetEndpoint("worker", "south", "report")
                .GetProxy<IPeerPoolProbe>().IdentifyAsync(ct) == 3);
            Require(await pool.Peers.GetEndpoint("worker", "north", "audit")
                .GetProxy<IPeerPoolProbe>().IdentifyAsync(ct) == 4);

            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            try
            {
                _ = await proxy.IdentifyAsync(cancelled.Token);
                throw new InvalidOperationException("An already cancelled request ran.");
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }

            var calls = Enumerable.Range(0, 32).Select(_ => proxy.IdentifyAsync(ct).AsTask()).ToArray();
            var ids = await Task.WhenAll(calls).WaitAsync(ct);
            Require(ids.SequenceEqual(Enumerable.Range(0, 32).Select(index => 1 + (index & 1))));
            Require(endpoint.TryGetSession(out var pinned) && pinned == first.Session);
            var direct = pinned!.GetProxy<IPeerPoolProbe>();
            Require(await direct.IdentifyAsync(ct) == 1 && await direct.IdentifyAsync(ct) == 1);

            // Reuse one cursor across shape changes. Output selection precedes
            // enumeration and the generated OneWay still targets a single peer.
            var deferred = proxy.RangeAsync(ct);
            await proxy.NotifyAsync(42);
            Require(await first.Service.Notify.Task.WaitAsync(ct) == 42 && !second.Service.Notify.Task.IsCompleted);
            Require(await proxy.SumAsync(Input(), Input(), ct) == 206);
            Require(await proxy.IdentifyAsync(ct) == 1);
            await using var reader = deferred.GetAsyncEnumerator(ct);
            Require(await reader.MoveNextAsync() && reader.Current == 201);
            Require(await reader.MoveNextAsync() && reader.Current == 202);
            Require(!await reader.MoveNextAsync());
        });

    [Test]
    public Task DialerGoAwayRoutesNewCallbacksToSiblingBeforeListenerDrainStarts()
        => WithListenerAsync(async (pool, ct) =>
        {
            var first = await pool.AddAsync(1, ct);
            var sibling = await pool.AddAsync(2, ct);
            var pair = await PeerFlowPair.CaptureAsync(first.Client, first.Session, ct);
            var endpoint = pool.Peers.GetEndpoint("worker", "north", "report");
            var proxy = endpoint.GetProxy<IPeerPoolProbe>();
            var stop = Task.CompletedTask;
            await IntegrationBehaviorTests.WithPeerDrainHeldAsync(first.Session, ct, async () =>
            {
                stop = first.Client.StopPeerGracefullyAsync(TimeSpan.FromSeconds(10), ct).AsTask();
                await pair.Forward.Server.Session.PeerTransport!.GoAwayReceived.WaitAsync(ct);
                // A fresh cursor would select the first registration if it still appeared active.
                Require(await proxy.IdentifyAsync(ct) == 2);
                Require(endpoint.TryGetSession(out var selected) && selected == sibling.Session);
                Require(pool.Peers.TryGetSession("worker", out var peer) && peer == sibling.Session);
                Require(pool.Peers.GetSessions("worker").Single() == sibling.Session);
                Require(pool.Peers.ActivePeerCount == 1 && pool.Peers.ActiveSessionCount == 1);
                Require(first.Session.State == PeerSessionState.Draining && !stop.IsCompleted);
            });
            await stop.WaitAsync(ct);
            Require(await proxy.IdentifyAsync(ct) == 2);
        });

    [Test]
    public Task DrainingSessionFinishesDuplexWhileNewCallsUseSiblingThenReplacement()
        => WithListenerAsync(async (pool, ct) =>
        {
            var first = await pool.AddAsync(1, ct);
            var sibling = await pool.AddAsync(2, ct);
            var proxy = pool.Peers.GetEndpoint("worker", "north", "report").GetProxy<IPeerPoolProbe>();
            var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var reader = proxy.DuplexAsync(Input(resume.Task), ct).GetAsyncEnumerator(ct);
            Require(await reader.MoveNextAsync().AsTask().WaitAsync(ct) && reader.Current == 101);
            var drain = first.Session.InitiateGoAwayAsync(cancellationToken: ct).AsTask();
            try
            {
                while (first.Session.State == PeerSessionState.Active)
                    await Task.Delay(1, ct);
                Require(first.Session.State == PeerSessionState.Draining && !drain.IsCompleted);
                Require(await proxy.IdentifyAsync(ct) == 2 && await proxy.IdentifyAsync(ct) == 2);
                Require(await sibling.Client.GetProxy<IPeerPoolProbe>().IdentifyAsync(ct) == 0);
            }
            finally { resume.TrySetResult(); }

            Require(await reader.MoveNextAsync().AsTask().WaitAsync(ct) && reader.Current == 102);
            Require(!await reader.MoveNextAsync().AsTask().WaitAsync(ct));
            await drain.WaitAsync(ct);
            await first.Client.StopAsync(ct);
            await sibling.Client.StopAsync(ct);
            while (pool.Peers.ActiveSessionCount != 0)
                await Task.Delay(1, ct);
            await UnavailableAsync(proxy, ct);

            var replacement = await pool.AddAsync(7, ct);
            Require(replacement.Session.SessionId != first.Session.SessionId);
            Require(await proxy.IdentifyAsync(ct) == 7);
        });

    [Test]
    public Task ExpiredSessionAndDisconnectedDeferredStreamCannotFallBackToOtherIdentities()
        => WithListenerAsync(async (pool, ct) =>
        {
            var expiring = await pool.AddAsync(8, ct);
            await pool.AddAsync(3, ct);
            var endpoint = pool.Peers.GetEndpoint("worker", "north", "report");
            var proxy = endpoint.GetProxy<IPeerPoolProbe>();
            Require(await proxy.IdentifyAsync(ct) == 8);
            var deferred = proxy.RangeAsync(ct);
            pool.Clock.SetUtcNow(pool.ExpiresAt);
            Require(expiring.Session.State == PeerSessionState.Draining && !endpoint.TryGetSession(out _));
            await UnavailableAsync(proxy, ct);
            await pool.AddAsync(2, ct);
            Require(await proxy.IdentifyAsync(ct) == 2);

            // Deferred enumeration must retain the selected reverse channel.
            try
            {
                await foreach (var item in deferred.WithCancellation(ct))
                    throw new InvalidOperationException($"A deferred stream migrated to another session ({item}).");
                throw new InvalidOperationException("An expired session returned a successful empty stream.");
            }
            catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.AuthenticationExpired) { }
        });

    private static async IAsyncEnumerable<int> Input(Task? resume = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        yield return 1;
        if (resume is not null)
            await resume.WaitAsync(ct);
        yield return 2;
    }

    private static async Task UnavailableAsync(IPeerPoolProbe proxy, CancellationToken ct)
    {
        try { _ = await proxy.IdentifyAsync(ct); }
        catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.Unavailable) { return; }
        throw new InvalidOperationException("A callback escaped its identity filter.");
    }

    private static void Require(bool condition, [CallerArgumentExpression(nameof(condition))] string? expression = null)
    {
        if (!condition)
            throw new InvalidOperationException(expression);
    }

    private static async Task WithListenerAsync(Func<Pool, CancellationToken, Task> exercise)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var expiresAt = clock.GetUtcNow().AddMinutes(5);
        var ready = Channel.CreateUnbounded<IPeerSession>();
        var listener = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .UseTimeProvider(clock).AddService<IPeerPoolProbe>(new Probe(0))
            .RequireAuthentication()
            .UseAuthenticator(SharpLinkAuthenticator.CreateServer((request, _) =>
            {
                var id = request.Payload.Span[0];
                var identity = new SharpLinkAuthenticationContext(id == 5 ? "other" : "worker",
                    id switch { 3 => "south", 6 => null, _ => "north" },
                    [id == 4 ? "audit" : "report"], id == 8 ? expiresAt : null);
                return ValueTask.FromResult(SharpLinkAuthenticationResult.Authenticate(identity));
            }))
            .OnPeerConnected(ready.Writer.CapturePeer);
        var port = ((IPEndPoint)listener.Transport!.LocalEndPoint!).Port;
        await using var server = listener.Build();
        await server.StartAsync(guard.Token);
        await using var pool = new Pool(server.Peers, port, clock, expiresAt, ready.Reader);
        await exercise(pool, guard.Token);
    }

    private sealed class Pool(ISharpLinkPeerRegistry peers, int port, ManualTimeProvider clock,
        DateTimeOffset expiresAt, ChannelReader<IPeerSession> ready) : IAsyncDisposable
    {
        private readonly List<ISharpLinkClient> _clients = [];
        internal ISharpLinkPeerRegistry Peers => peers;
        internal ManualTimeProvider Clock => clock;
        internal DateTimeOffset ExpiresAt => expiresAt;

        internal async Task<(ISharpLinkClient Client, IPeerSession Session, Probe Service)> AddAsync(
            byte id, CancellationToken ct)
        {
            var service = new Probe(id);
            var client = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port)
                .UseTimeProvider(new ManualTimeProvider()).UseRequestTimeout()
                .UseAuthenticator(SharpLinkAuthenticator.CreateClient(_ =>
                    ValueTask.FromResult<ReadOnlyMemory<byte>>(new byte[] { id })))
                .AddService<IPeerPoolProbe>(service).Build();
            _clients.Add(client);
            await client.ConnectAsync(ct);
            return (client, await ready.ReadAsync(ct), service);
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var client in _clients)
                await client.DisposeAsync();
        }
    }

    internal sealed class Probe(int id) : IPeerPoolProbe
    {
        internal readonly TaskCompletionSource<int> Notify = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ValueTask<int> IdentifyAsync(CancellationToken ct) => ValueTask.FromResult(id);

        public ValueTask NotifyAsync(int value)
        {
            Notify.TrySetResult(value);
            return ValueTask.CompletedTask;
        }

        public async ValueTask<int> SumAsync(IAsyncEnumerable<int> a, IAsyncEnumerable<int> b, CancellationToken ct)
        {
            var total = id * 100;
            await foreach (var item in a.WithCancellation(ct))
                total += item;
            await foreach (var item in b.WithCancellation(ct))
                total += item;
            return total;
        }

        public async IAsyncEnumerable<int> RangeAsync([EnumeratorCancellation] CancellationToken ct)
        {
            await foreach (var item in Input().WithCancellation(ct))
                yield return id * 100 + item;
        }

        public async IAsyncEnumerable<int> DuplexAsync(
            IAsyncEnumerable<int> values, [EnumeratorCancellation] CancellationToken ct)
        {
            await foreach (var item in values.WithCancellation(ct))
                yield return id * 100 + item;
        }
    }
}

[RpcContract]
public interface IPeerPoolProbe : IService
{
    ValueTask<int> IdentifyAsync(CancellationToken ct);
    [Oneway, NonCancellable]
    ValueTask NotifyAsync(int value);
    ValueTask<int> SumAsync(IAsyncEnumerable<int> a, IAsyncEnumerable<int> b, CancellationToken ct);
    IAsyncEnumerable<int> RangeAsync(CancellationToken ct);
    IAsyncEnumerable<int> DuplexAsync(IAsyncEnumerable<int> values, CancellationToken ct);
}
