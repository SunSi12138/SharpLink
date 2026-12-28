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

    private static async Task VerifyFullQueueShutdownAsync(TestCertificates certs, CancellationToken token)
    {
        await using var listener = await QuicServerTransportListener.ListenAsync(
            new IPEndPoint(IPAddress.Loopback, 0), certs.Server, token, maxPhysicalConnections: 2);
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        listener.ReadyWriterBlocked = blocked;

        // Keep one delivered stream on each connection so a connection close cannot hide a leak.
        await using var first = await ConnectPeerAsync(listener, certs, token);
        await using var second = await ConnectPeerAsync(listener, certs, token);
        await using var left = await first.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, token);
        await left.WriteAsync(new byte[] { 1 }, token);
        await using var remoteLeft = await listener.AcceptAsync(token);
        await ReceiveAsync(remoteLeft, 1, token);
        await using var right = await second.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, token);
        await right.WriteAsync(new byte[] { 2 }, token);
        await using var remoteRight = await listener.AcceptAsync(token);
        await ReceiveAsync(remoteRight, 2, token);

        var unclaimed = new List<QuicStream>();
        try
        {
            for (var i = 0; i < 65; i++)
            {
                var peer = i % 2 == 0 ? first : second;
                var stream = await peer.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, token);
                unclaimed.Add(stream);
                await stream.WriteAsync(new byte[] { (byte)i }, token);
            }
            await blocked.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
            if (listener.ReadyCount != 64 || listener.ConnectionsAccepted != 2)
                throw new InvalidDataException("Expected a full queue and one blocked session writer.");

            await Task.WhenAll(listener.DisposeAsync().AsTask(), listener.DisposeAsync().AsTask()).WaitAsync(token);
            if (listener.ReadyCount != 0)
                throw new InvalidDataException("Listener shutdown left sessions in the queue.");
            var buffer = new byte[1];
            foreach (var stream in unclaimed)
            {
                if (await stream.ReadAsync(buffer, token) != 0)
                    throw new InvalidDataException("Expected EOF on every unclaimed session.");
            }

            await CheckDeliveredAsync(left, remoteLeft, 3);
            await CheckDeliveredAsync(right, remoteRight, 4);
            var firstClose = first.AcceptInboundStreamAsync(token).AsTask();
            var secondClose = second.AcceptInboundStreamAsync(token).AsTask();
            await remoteLeft.DisposeAsync();
            await remoteRight.DisposeAsync();
            await Task.WhenAll(ExpectServerCloseAsync(firstClose, token), ExpectServerCloseAsync(secondClose, token));

            async Task CheckDeliveredAsync(QuicStream stream, ITransportConnection session, byte value)
            {
                await stream.WriteAsync(new byte[] { value }, token);
                await ReceiveAsync(session, value, token);
                await SendAsync(session, value, token);
                if (await stream.ReadAsync(buffer, token) != 1 || buffer[0] != value)
                    throw new InvalidDataException("A delivered stream did not survive listener shutdown.");
            }
        }
        finally
        {
            await Task.WhenAll(unclaimed.Select(stream => stream.DisposeAsync().AsTask()));
        }
    }
}
