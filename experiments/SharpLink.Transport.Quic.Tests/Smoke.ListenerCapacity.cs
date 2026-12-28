namespace SharpLink.Transport.Quic.Tests;

internal static partial class Smoke
{
    private static async Task VerifyListenerCapacityAsync(TestCertificates certs, CancellationToken token)
    {
        var endpoint = new IPEndPoint(IPAddress.Loopback, 0);
        foreach (var limit in new[] { 0, 257 })
        {
            try
            {
                await using var invalid = await QuicServerTransportListener.ListenAsync(
                    endpoint, certs.Server, token, maxPhysicalConnections: limit);
                throw new InvalidDataException("Invalid listener capacity accepted.");
            }
            catch (ArgumentOutOfRangeException ex) when (ex.ParamName == "maxPhysicalConnections")
            {
            }
        }

        foreach (var limit in new[] { 1, 256 })
        {
            await using var idle = await QuicServerTransportListener.ListenAsync(
                endpoint, certs.Server, token, maxPhysicalConnections: limit);
        }

        await using var standard = await QuicServerTransportListener.ListenAsync(endpoint, certs.Server, token);
        await VerifyFullListenerAsync(standard, 16, certs, token);
        await using var larger = await QuicServerTransportListener.ListenAsync(
            endpoint, certs.Server, token, maxPhysicalConnections: 18);
        await VerifyFullListenerAsync(larger, 18, certs, token);
    }

    private static async Task VerifyFullListenerAsync(QuicServerTransportListener listener, int limit,
        TestCertificates certs, CancellationToken token)
    {
        var endpoint = (IPEndPoint)listener.LocalEndPoint;
        await using var first = new QuicClientTransportFactory(endpoint, "localhost", certs.Root,
            physicalConnections: limit / 2);
        await using var second = new QuicClientTransportFactory(endpoint, "localhost", certs.Root,
            physicalConnections: limit / 2);
        var clients = new List<QuicSessionConnection>();
        var peers = new List<QuicSessionConnection>();
        try
        {
            for (var i = 0; i < limit; i++)
            {
                var client = (QuicSessionConnection)await (i % 2 == 0 ? first : second).ConnectAsync(token);
                clients.Add(client);
                await SendAsync(client, (byte)i, token);
                var peer = (QuicSessionConnection)await listener.AcceptAsync(token);
                peers.Add(peer);
                await ReceiveAsync(peer, (byte)i, token);
            }
            if (clients.Select(c => c.PhysicalConnectionId).Distinct().Count() != limit ||
                peers.Select(c => c.PhysicalConnectionId).Distinct().Count() != limit ||
                listener.ConnectionsAccepted != limit)
                throw new InvalidDataException("The listener did not fill every physical connection slot.");

            // TLS can complete in the backlog. Cancelling one session accept must leave the peer queued.
            await using var extra = new QuicClientTransportFactory(endpoint, "localhost", certs.Root,
                physicalConnections: 2);
            await using var waiting = await extra.ConnectAsync(token);
            await SendAsync(waiting, 100, token);
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                timeout.CancelAfter(TimeSpan.FromMilliseconds(200));
                try
                {
                    await using var unexpected = await listener.AcceptAsync(timeout.Token);
                    throw new InvalidDataException("A session exceeded the physical connection limit.");
                }
                catch (OperationCanceledException) when (timeout.IsCancellationRequested && !token.IsCancellationRequested)
                {
                }
            }
            if (listener.ConnectionsAccepted != limit)
                throw new InvalidDataException("A queued peer was admitted before a slot was released.");
            for (var i = 0; i < limit; i++)
            {
                await SendAsync(peers[i], (byte)i, token);
                await ReceiveAsync(clients[i], (byte)i, token);
            }

            // All other connections retain their session owners when the first factory stops.
            await first.DisposeAsync();
            await clients[0].DisposeAsync();
            await peers[0].DisposeAsync();
            await using var admitted = await listener.AcceptAsync(token);
            await ReceiveAsync(admitted, 100, token);
            await SendAsync(admitted, 101, token);
            await ReceiveAsync(waiting, 101, token);

            await using var queued = await extra.ConnectAsync(token);
            await SendAsync(queued, 102, token);
            var pending = listener.AcceptAsync(token);
            await Task.WhenAll(listener.DisposeAsync().AsTask(), listener.DisposeAsync().AsTask()).WaitAsync(token);
            try
            {
                await using var unexpected = await pending;
                throw new InvalidDataException("A queued session escaped listener shutdown.");
            }
            catch (ObjectDisposedException)
            {
            }
            if (listener.ConnectionsAccepted != limit + 1 || listener.ConnectionsRejected != 0)
                throw new InvalidDataException("The listener did not reuse exactly one slot.");
            for (var i = 1; i < limit; i++)
            {
                await SendAsync(clients[i], (byte)i, token);
                await ReceiveAsync(peers[i], (byte)i, token);
            }
            await SendAsync(waiting, 103, token);
            await ReceiveAsync(admitted, 103, token);
        }
        finally
        {
            await Task.WhenAll(clients.Concat(peers).Select(session => session.DisposeAsync().AsTask()));
        }
    }
}
