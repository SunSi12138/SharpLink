namespace SharpLink.Transport.Quic.Tests;

internal static partial class Smoke
{
    private static async Task VerifyPhysicalPoolAsync(TestCertificates certs, CancellationToken token)
    {
        await VerifyOverlappingOpeningsAsync(certs, token);
        await VerifyQueuedHandshakeCancellationAsync(certs, stopFactory: false, token);
        await VerifyQueuedHandshakeCancellationAsync(certs, stopFactory: true, token);

        await using var listener = await QuicServerTransportListener.ListenAsync(
            new IPEndPoint(IPAddress.Loopback, 0), certs.Server, token);
        var endpoint = (IPEndPoint)listener.LocalEndPoint;
        foreach (var limit in new[] { 0, 17 })
        {
            try
            {
                await using var invalid = new QuicClientTransportFactory(endpoint, "localhost", certs.Root,
                    physicalConnections: limit);
                throw new InvalidDataException("Invalid physical connection limit accepted.");
            }
            catch (ArgumentOutOfRangeException ex) when (ex.ParamName == "physicalConnections")
            {
            }
        }

        await using var factory = new QuicClientTransportFactory(endpoint, "localhost", certs.Root,
            physicalConnections: 3);
        var dials = Enumerable.Range(0, 6).Select(_ => factory.ConnectAsync(token).AsTask()).ToArray();
        var peers = new List<QuicSessionConnection>();
        try
        {
            var sessions = (await Task.WhenAll(dials)).Cast<QuicSessionConnection>().ToArray();
            foreach (var session in sessions)
            {
                await SendAsync(session, 1, token);
                var peer = (QuicSessionConnection)await listener.AcceptAsync(token);
                peers.Add(peer);
                await ReceiveAsync(peer, 1, token);
                if (peer.StreamId != session.StreamId)
                    throw new InvalidDataException("Stream IDs did not match.");
            }

            static bool Balanced(IEnumerable<QuicSessionConnection> streams)
            {
                var groups = streams.GroupBy(stream => stream.PhysicalConnectionId).ToArray();
                return groups.Length == 3 && groups.All(group =>
                    group.Select(stream => stream.StreamId).Order().SequenceEqual(new long[] { 0, 4 }));
            }

            if (!Balanced(sessions) || !Balanced(peers) || factory.ConnectionsOpened != 3 ||
                factory.StreamsOpened != 6 || listener.ConnectionsAccepted != 3)
                throw new InvalidDataException("Expected two sessions on each of three QUIC connections.");
            if (factory.Openings is not [{ Caller: >= 0, Processor: >= 0, Dispatched: false },
                { Caller: >= 0, Processor: >= 0 }, { Caller: >= 0, Processor: >= 0 }])
                throw new InvalidDataException("Missing physical connection opening samples.");

            await sessions[^1].DisposeAsync();
            await peers[^1].DisposeAsync();
            await using var refill = (QuicSessionConnection)await factory.ConnectAsync(token);
            if (refill.PhysicalConnectionId != sessions[^1].PhysicalConnectionId || refill.StreamId != 8 ||
                factory.ConnectionsOpened != 3 || factory.StreamsOpened != 7)
                throw new InvalidDataException("Expected reuse of the least loaded connection.");
            await SendAsync(refill, 2, token);
            await using var remote = (QuicSessionConnection)await listener.AcceptAsync(token);
            await ReceiveAsync(remote, 2, token);
            if (remote.PhysicalConnectionId != peers[^1].PhysicalConnectionId || remote.StreamId != 8)
                throw new InvalidDataException("Replacement stream arrived on another connection.");

            await factory.DisposeAsync();
            await listener.DisposeAsync();
            for (var i = 0; i < sessions.Length - 1; i++)
            {
                await SendAsync(peers[i], 3, token);
                await ReceiveAsync(sessions[i], 3, token);
            }
            await SendAsync(refill, 4, token);
            await ReceiveAsync(remote, 4, token);
        }
        finally
        {
            await Task.WhenAll(dials.Where(dial => dial.IsCompletedSuccessfully).Select(dial => dial.Result)
                .Concat(peers).Select(session => session.DisposeAsync().AsTask()));
        }
    }

    private static async Task VerifyRetirementAsync(TestCertificates certs, CancellationToken token)
    {
        SslApplicationProtocol protocol = new("sharplink-v2-exp1");
        await using var listener = await QuicListener.ListenAsync(new QuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ApplicationProtocols = [protocol],
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new QuicServerConnectionOptions
            {
                DefaultCloseErrorCode = 0,
                DefaultStreamErrorCode = 1,
                MaxInboundBidirectionalStreams = 1,
                ServerAuthenticationOptions = new SslServerAuthenticationOptions
                {
                    ServerCertificate = certs.Server,
                    ApplicationProtocols = [protocol]
                }
            })
        }, token);
        await using var factory = new QuicClientTransportFactory(listener.LocalEndPoint, "localhost", certs.Root,
            physicalConnections: 2);
        var accept = listener.AcceptConnectionAsync(token);
        await using var first = (QuicSessionConnection)await factory.ConnectAsync(token);
        await using var failed = await accept;
        await SendAsync(first, 1, token);
        await using var victim = await failed.AcceptInboundStreamAsync(token);
        accept = listener.AcceptConnectionAsync(token);
        await using var second = (QuicSessionConnection)await factory.ConnectAsync(token);
        await using var healthy = await accept;
        await SendAsync(second, 1, token);
        await using var peer = await healthy.AcceptInboundStreamAsync(token);
        var buffer = new byte[1];
        if (await peer.ReadAsync(buffer, token) != 1 || buffer[0] != 1)
            throw new InvalidDataException("Healthy connection did not receive data.");

        await failed.CloseAsync(42, token);
        try
        {
            await ReceiveAsync(first, 1, token);
            throw new InvalidDataException("Physical disconnect went unnoticed.");
        }
        catch (QuicException ex) when (ex.QuicError == QuicError.ConnectionAborted && ex.ApplicationErrorCode == 42)
        {
        }
        await first.DisposeAsync();
        try
        {
            await using var unexpected = await factory.ConnectAsync(token);
            throw new InvalidDataException("Dial to a closed connection was replayed.");
        }
        catch (QuicException ex) when (ex.QuicError == QuicError.ConnectionAborted)
        {
        }
        accept = listener.AcceptConnectionAsync(token);
        await using var replacement = (QuicSessionConnection)await factory.ConnectAsync(token);
        await using var restored = await accept;
        if (replacement.PhysicalConnectionId == first.PhysicalConnectionId ||
            replacement.PhysicalConnectionId == second.PhysicalConnectionId || replacement.StreamId != 0 ||
            factory.ConnectionsOpened != 3 || factory.StreamsOpened != 3)
            throw new InvalidDataException("Expected exactly one replacement connection.");

        // Each peer allows just one stream. Cancel a blocked open, then stop with both slots blocked.
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        var cancelled = factory.ConnectAsync(cancellation.Token);
        cancellation.Cancel();
        await ExpectCancelledAsync(cancelled);
        var pending = factory.ConnectAsync(token);
        var other = factory.ConnectAsync(token);
        await Task.WhenAll(factory.DisposeAsync().AsTask(), factory.DisposeAsync().AsTask());
        await ExpectCancelledAsync(pending);
        await ExpectCancelledAsync(other);
        try
        {
            await using var unexpected = await factory.ConnectAsync(token);
            throw new InvalidDataException("Stopped pool accepted a session.");
        }
        catch (ObjectDisposedException)
        {
        }
        await peer.WriteAsync(new byte[] { 2 }, token);
        await ReceiveAsync(second, 2, token);
        await SendAsync(replacement, 3, token);
        await using var fresh = await restored.AcceptInboundStreamAsync(token);
        if (await fresh.ReadAsync(buffer, token) != 1 || buffer[0] != 3)
            throw new InvalidDataException("Replacement session did not survive factory stop.");

        foreach (var stopFactory in new[] { false, true })
        {
            await VerifyDelayedCancellationAsync(stopFactory, queued: false);
            await VerifyDelayedCancellationAsync(stopFactory, queued: true);
        }

        async Task VerifyDelayedCancellationAsync(bool stopFactory, bool queued)
        {
            await using var pool = new QuicClientTransportFactory(listener.LocalEndPoint, "localhost", certs.Root);
            var next = listener.AcceptConnectionAsync(token);
            await using var session = (QuicSessionConnection)await pool.ConnectAsync(token);
            await using var connection = await next;
            await SendAsync(session, 5, token);
            await using var onlyStream = await connection.AcceptInboundStreamAsync(token);
            if (await onlyStream.ReadAsync(buffer, token) != 1 || buffer[0] != 5)
                throw new InvalidDataException("The stream limit was not occupied.");

            // The holder owns the slot while waiting for stream credit. Cancelling
            // just the holder gives the queued dial the slot but no stream credit.
            using var holder = CancellationTokenSource.CreateLinkedTokenSource(token);
            var blocked = queued ? pool.ConnectAsync(holder.Token).AsTask() : null;
            using var caller = CancellationTokenSource.CreateLinkedTokenSource(token);
            var waiting = pool.ConnectAsync(caller.Token).AsTask();
            if (waiting.IsCompleted || blocked is { IsCompleted: true })
                throw new InvalidDataException("Expected a blocked stream open.");

            await DuringDelayedCancellationAsync(pool, caller, stopFactory, token, async () =>
            {
                if (blocked is not null)
                {
                    holder.Cancel();
                    await ExpectCancelledAsync(new(blocked.WaitAsync(TimeSpan.FromSeconds(5), token)));
                }
                else
                {
                    // Replenish credit for an open already inside the native API.
                    await Task.WhenAll(onlyStream.DisposeAsync().AsTask(), session.DisposeAsync().AsTask()).WaitAsync(token);
                }
                await ExpectCancelledAsync(new(waiting.WaitAsync(TimeSpan.FromSeconds(5), token)));
                token.ThrowIfCancellationRequested();
                if (pool.StreamsOpened != 1)
                    throw new InvalidDataException("A canceled attempt was published.");
            });
        }
    }

    private static async Task DuringDelayedCancellationAsync(QuicClientTransportFactory pool,
        CancellationTokenSource caller, bool stopFactory, CancellationToken token, Func<Task> verify)
    {
        // The most recent registration runs first. Keep the linked source live
        // while the slot owner exits and the original source is already cancelled.
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        using var registration = (stopFactory ? pool.Stopping : caller.Token).Register(() =>
        {
            entered.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(8)))
                throw new TimeoutException("Cancellation was never released.");
        });
        var stopping = stopFactory ? pool.DisposeAsync().AsTask() : caller.CancelAsync();
        try
        {
            await entered.Task.WaitAsync(token);
            await verify();
        }
        finally
        {
            release.Set();
            await stopping.WaitAsync(token);
        }
    }

    private static async Task ExpectCancelledAsync(ValueTask<ITransportConnection> attempt)
    {
        try
        {
            await using var unexpected = await attempt;
            throw new InvalidDataException("Cancelled open succeeded.");
        }
        catch (OperationCanceledException)
        {
        }
    }
}
