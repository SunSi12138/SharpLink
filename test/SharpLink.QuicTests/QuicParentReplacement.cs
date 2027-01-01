using System.Collections.Concurrent;

namespace SharpLink.Transport.Quic.Tests;

internal static partial class Smoke
{
    private sealed class RecordingListener(QuicServerTransportListener listener) : IServerTransportListener
    {
        internal readonly ConcurrentQueue<QuicSessionConnection> Accepted = new();
        public EndPoint LocalEndPoint => listener.LocalEndPoint;
        public ValueTask DisposeAsync() => listener.DisposeAsync();

        public async ValueTask<ITransportConnection> AcceptAsync(CancellationToken cancellationToken)
        {
            var session = (QuicSessionConnection)await listener.AcceptAsync(cancellationToken);
            Accepted.Enqueue(session);
            return session;
        }
    }

    private sealed class InFlightEcho : IQuicEcho
    {
        internal readonly int[] Seen = new int[5];
        internal readonly TaskCompletionSource[] Started = [Signal(), Signal()];
        internal readonly TaskCompletionSource[] Cancelled = [Signal(), Signal()];

        private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<int> Echo(int value, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref Seen[value]) != 1)
                throw new InvalidDataException("A request was replayed.");
            if (value >= Started.Length) return value;
            Started[value].SetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                throw new InvalidDataException("A blocked request completed unexpectedly.");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                Cancelled[value].SetResult();
                throw;
            }
        }
    }

    private static async Task VerifyParentReplacementAsync(TestCertificates certs, CancellationToken token)
    {
        await using var listener = await QuicServerTransportListener.ListenAsync(
            new IPEndPoint(IPAddress.Loopback, 0), certs.Server, token);
        var recording = new RecordingListener(listener);
        await using var server = SharpLinkNode.CreateBuilder()
            .Listen("in", _ => ValueTask.FromResult<IServerTransportListener>(recording))
            .AllowAnonymous("in").Build();
        var echo = new InFlightEcho();
        await using var service = await server.CreateServiceAsync<IQuicEcho>(echo, Expose.On("in"), token);
        await server.StartAsync(token);

        await using var pool = new QuicClientTransportFactory((IPEndPoint)listener.LocalEndPoint, "localhost",
            new() { PrivateRoot = certs.Root, DialConnections = 2, SessionsPerConnection = 2 });
        await using var client = SharpLinkNode.CreateBuilder().Dial("out", () => pool).AllowAnonymous("out").Build();
        await client.StartAsync(token);
        await using var first = await client.OpenSessionAsync("out", token);
        await using var healthy = await client.OpenSessionAsync("out", token);
        await using var sibling = await client.OpenSessionAsync("out", token);
        var peers = recording.Accepted.ToArray();
        if (peers.Length != 3 || peers[0].PhysicalConnectionId != peers[2].PhysicalConnectionId ||
            peers[0].PhysicalConnectionId == peers[1].PhysicalConnectionId || pool.ConnectionsOpened != 2)
            throw new InvalidDataException("Expected two sibling sessions and one isolated session.");

        // Both requests have crossed the wire and entered distinct handlers. Neither has replied.
        var left = first.GetProxy<IQuicEcho>().Echo(0, token).AsTask();
        var right = sibling.GetProxy<IQuicEcho>().Echo(1, token).AsTask();
        await Task.WhenAll(echo.Started.Select(signal => signal.Task)).WaitAsync(TimeSpan.FromSeconds(10), token);
        await peers[0].ParentConnection.CloseAsync(42, token);
        await Task.WhenAll(ExpectUnknownAsync(left), ExpectUnknownAsync(right));
        await Task.WhenAll(echo.Cancelled.Select(signal => signal.Task)).WaitAsync(TimeSpan.FromSeconds(10), token);
        await Task.WhenAll(first.DisposeAsync().AsTask(), sibling.DisposeAsync().AsTask());
        var survivor = healthy.GetProxy<IQuicEcho>();
        if (await survivor.Echo(2, token) != 2 || pool.StreamsOpened != 3 || pool.ConnectionsOpened != 2)
            throw new InvalidDataException("Parent failure interrupted or replaced the healthy session.");

        // The first explicit dial observes and retires the stale slot. Only a subsequent dial refills it.
        try
        {
            await using var unexpected = await client.OpenSessionAsync("out", token);
            throw new InvalidDataException("A failed open was silently retried.");
        }
        catch (QuicException error) when (error.QuicError == QuicError.ConnectionAborted) { }
        await using var replacement = await client.OpenSessionAsync("out", token);
        var restored = recording.Accepted.ToArray();
        if (restored.Length != 4 || restored[3].StreamId != 0 ||
            peers.Any(peer => peer.PhysicalConnectionId == restored[3].PhysicalConnectionId) ||
            listener.ConnectionsAccepted != 3 || pool.ConnectionsOpened != 3 || pool.StreamsOpened != 4)
            throw new InvalidDataException("Expected exactly one new physical connection and stream.");
        if (await replacement.GetProxy<IQuicEcho>().Echo(3, token) != 3 || await survivor.Echo(4, token) != 4 ||
            echo.Seen.Any(count => count != 1))
            throw new InvalidDataException("Missing or duplicate execution after parent replacement.");

        async Task ExpectUnknownAsync(Task<int> call)
        {
            try
            {
                await call.WaitAsync(TimeSpan.FromSeconds(10), token);
                throw new InvalidDataException("Disconnected RPC received a reply.");
            }
            catch (RpcDeliveryException error) when (error.OutcomeUnknown) { }
        }
    }
}
