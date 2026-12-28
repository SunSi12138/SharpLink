namespace SharpLink.Transport.Quic.Tests;

internal static partial class Smoke
{
    internal static async Task RunAsync(CancellationToken token)
    {
        await SessionAdapterSmoke.VerifyReaderAsync(token);
        await SessionAdapterSmoke.VerifyWriterAsync();
        using var certs = new TestCertificates();
        await VerifyStreamsAsync(certs, token);
        await VerifyPhysicalPoolAsync(certs, token);
        await VerifyListenerCapacityAsync(certs, token);
        await VerifyFullQueueShutdownAsync(certs, token);
        await VerifyRetirementAsync(certs, token);
        await VerifyDisconnectAsync(certs, false, token);
        await VerifyDisconnectAsync(certs, true, token);
        await VerifyWorkloadAsync("quic", certs, token);
        await VerifyWorkloadAsync("quic-split", certs, token);
        await VerifyWorkloadAsync("quic", certs, token, new ProbeMapping("striped", 2));
        await VerifyWorkloadAsync("quic-split", certs, token, new ProbeMapping("isolated", 1));
        await VerifyWorkloadAsync("quic", certs, token, new ProbeMapping("cyclic", 0));
        await VerifyWorkloadAsync("quic", certs, token, new ProbeMapping("owned", 0));
    }

    private static async Task VerifyWorkloadAsync(string transport, TestCertificates certs, CancellationToken token,
        ProbeMapping? mapping = null)
    {
        using var credential = ProbeCredential.Random();
        await using var host = await Program.StartAsync(transport, new IPEndPoint(IPAddress.Loopback, 0),
            certs.Server, credential, token, measuredCount: 24);
        var endpoint = (IPEndPoint)host.Endpoint;
        if (transport == "quic" && mapping is null)
        {
            using var wrong = new TestCertificates();
            await ExpectCertificateFailureAsync(endpoint, "localhost", wrong.Root, token);
            await ExpectCertificateFailureAsync(endpoint, "wrong.invalid", certs.Root, token);
            await ExpectProtocolFailureAsync(endpoint, certs.Root, token);
            await ExpectCredentialRejectionAsync(endpoint, certs.Root, token);
        }
        // A rejected peer must not terminate the SharpLink accept loop.
        var sessions = mapping?.UsesWorkers == true ? 6 : 3;
        if (await Program.RunClientAsync(transport, endpoint, certs.Root, sessions, 6, 24, "mixed", 3, credential, token, mapping) != 0)
            throw new InvalidDataException($"The {transport} RPC workload failed.");
        var report = await host.Ledger!.StopAsync(host.Runtime, token);
        if (report.Cpu.ElapsedMs <= 0 || report.Cpu.UserMs < 0 || report.Cpu.SystemMs < 0)
            throw new InvalidDataException("Invalid server CPU measurement.");
        if (!report.Drained || report.Started != 28 ||
            !report.Calls.Select(call => call.Id).ToHashSet().SetEquals(Enumerable.Range(-4, 28)))
            throw new InvalidDataException("Missing, duplicate or incomplete server operations.");
        foreach (var call in report.Calls)
        {
            var index = call.Id == -1 ? 0 : call.Id < 0 ? -2 - call.Id : call.Id;
            var expected = (index % 3) switch
            {
                0 => ("unary", 0, 0, 0),
                1 => ("named", 8, 8, 0),
                _ => ("duplex", 8, 0, 8)
            };
            if ((call.Method, call.LeftItems, call.RightItems, call.OutputItems) != expected)
                throw new InvalidDataException($"Unexpected server operation at {call.Id}.");
        }
    }

    private static async Task ExpectCredentialRejectionAsync(IPEndPoint endpoint, X509Certificate2 root,
        CancellationToken token)
    {
        using var wrong = ProbeCredential.Random();
        await using var client = SharpLinkClientBuilder.Create()
            .UseTransport(new QuicClientTransportFactory(endpoint, "localhost", root))
            .UseAuthenticator(wrong.Client()).DisableRequestTimeout().Build();
        try
        {
            await client.ConnectAsync(token);
        }
        catch (SharpLinkException ex) when (ex.Code == SharpLinkErrorCode.AuthenticationRejected)
        {
            return;
        }
        throw new InvalidDataException("The server accepted an incorrect application credential.");
    }

    private static ValueTask<QuicConnection> ConnectPeerAsync(QuicServerTransportListener listener,
        TestCertificates certs, CancellationToken token)
    {
        var tls = TestCertificates.ClientTls(certs.Root);
        tls.ApplicationProtocols = [new SslApplicationProtocol("sharplink-v2-exp1")];
        return QuicConnection.ConnectAsync(new QuicClientConnectionOptions
        {
            RemoteEndPoint = listener.LocalEndPoint,
            DefaultStreamErrorCode = 1,
            DefaultCloseErrorCode = 0,
            MaxInboundBidirectionalStreams = 1,
            ClientAuthenticationOptions = tls
        }, token);
    }

    private static async Task ExpectServerCloseAsync(Task<QuicStream> close, CancellationToken token)
    {
        QuicStream unexpected;
        try
        {
            unexpected = await close.WaitAsync(TimeSpan.FromSeconds(5), token);
        }
        catch (QuicException ex) when (ex.QuicError == QuicError.ConnectionAborted &&
            ex.ApplicationErrorCode == 0)
        {
            return;
        }
        await unexpected.DisposeAsync();
        throw new InvalidDataException("Unexpected server-initiated stream.");
    }

    private static async Task VerifyDisconnectAsync(TestCertificates certs, bool releaseLastOwner, CancellationToken token)
    {
        await using var listener = await QuicServerTransportListener.ListenAsync(
            new IPEndPoint(IPAddress.Loopback, 0), certs.Server, token);
        await using var peer = await ConnectPeerAsync(listener, certs, token);
        await using var first = await peer.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, token);
        await first.WriteAsync(new byte[] { 1 }, token);
        await using var remoteFirst = await listener.AcceptAsync(token);
        await ReceiveAsync(remoteFirst, 1, token);
        await using var second = await peer.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, token);
        await second.WriteAsync(new byte[] { 2 }, token);
        await using var remoteSecond = await listener.AcceptAsync(token);
        await ReceiveAsync(remoteSecond, 2, token);

        if (releaseLastOwner)
        {
            // Observe the peer's CONNECTION_CLOSE directly, with no pending stream read
            // that could mistake a stream FIN or RESET for physical connection teardown.
            var close = peer.AcceptInboundStreamAsync(token).AsTask();
            await listener.DisposeAsync();
            await remoteFirst.DisposeAsync();
            await SendAsync(remoteSecond, 3, token);
            var buffer = new byte[1];
            if (await second.ReadAsync(buffer, token) != 1 || buffer[0] != 3 || close.IsCompleted)
                throw new InvalidDataException("Connection closed before the last session ended.");
            await remoteSecond.DisposeAsync();
            await ExpectServerCloseAsync(close, token);
            return;
        }

        async Task ObserveCloseAsync(ITransportConnection session)
        {
            try
            {
                var data = await session.Input.ReadAsync(token);
                session.Input.AdvanceTo(data.Buffer.End);
                throw new InvalidDataException("Missing physical connection abort.");
            }
            catch (QuicException ex) when (ex.QuicError == QuicError.ConnectionAborted &&
                ex.ApplicationErrorCode == 42)
            {
            }
        }

        var closed = Task.WhenAll(ObserveCloseAsync(remoteFirst), ObserveCloseAsync(remoteSecond));
        await peer.CloseAsync(42, token);
        await closed;
    }

    private static async Task ExpectCertificateFailureAsync(IPEndPoint endpoint, string name,
        X509Certificate2 root, CancellationToken token)
    {
        await using var factory = new QuicClientTransportFactory(endpoint, name, root);
        ITransportConnection unexpected;
        try
        {
            unexpected = await factory.ConnectAsync(token);
        }
        catch (AuthenticationException)
        {
            return;
        }
        await unexpected.DisposeAsync();
        throw new InvalidDataException("A peer with an invalid certificate was accepted.");
    }

    private static async Task ExpectProtocolFailureAsync(IPEndPoint endpoint, X509Certificate2 root,
        CancellationToken token)
    {
        ValueTask<QuicConnection> ConnectAsync(string protocol)
        {
            var tls = TestCertificates.ClientTls(root);
            tls.ApplicationProtocols = [new SslApplicationProtocol(protocol)];
            return QuicConnection.ConnectAsync(new QuicClientConnectionOptions
            {
                RemoteEndPoint = endpoint,
                DefaultStreamErrorCode = 1,
                DefaultCloseErrorCode = 0,
                ClientAuthenticationOptions = tls,
                HandshakeTimeout = TimeSpan.FromSeconds(10)
            }, token);
        }
        const string expected = "sharplink-v2-exp1";
        await using var control = await ConnectAsync(expected);
        if (control.NegotiatedApplicationProtocol != new SslApplicationProtocol(expected) ||
            control.SslProtocol != SslProtocols.Tls13)
            throw new InvalidDataException("ALPN positive control failed.");
        QuicConnection unexpected;
        try
        {
            unexpected = await ConnectAsync("different-protocol");
        }
        catch (AuthenticationException ex) when (IsAlpnFailure(ex.HResult))
        {
            return;
        }
        catch (QuicException ex) when (ex.QuicError == QuicError.TransportError &&
            ex.TransportErrorCode == 0x178) // QUIC CRYPTO_ERROR + TLS no_application_protocol (120).
        {
            return;
        }
        await unexpected.DisposeAsync();
        throw new InvalidDataException("A peer with a mismatched ALPN was accepted.");
    }

    // System.Net.Quic ThrowHelper preserves the native status in HResult. Accept only
    // QUIC_STATUS_ALPN_NEG_FAILURE or QUIC_STATUS_TLS_ALERT(120) from msquic_{posix,winuser}.h.
    private static bool IsAlpnFailure(int status)
    {
        if (OperatingSystem.IsWindows())
            return unchecked((uint)status) is 0x80410007 or 0x80410178;
        return status == (OperatingSystem.IsMacOS() ? 42 : 92) || status == 0x0BEBC378;
    }

    private static async Task VerifyStreamsAsync(TestCertificates certs, CancellationToken token)
    {
        await using var listener = await QuicServerTransportListener.ListenAsync(
            new IPEndPoint(IPAddress.Loopback, 0), certs.Server, token);
        await using var factory = new QuicClientTransportFactory((IPEndPoint)listener.LocalEndPoint,
            "localhost", certs.Root);
        using (var cancelled = new CancellationTokenSource())
        {
            var accept = listener.AcceptAsync(cancelled.Token);
            cancelled.Cancel();
            try
            {
                await using var unexpected = await accept;
                throw new InvalidDataException("Canceled accept succeeded.");
            }
            catch (OperationCanceledException) when (cancelled.IsCancellationRequested)
            {
            }
        }

        await using var first = (QuicSessionConnection)await factory.ConnectAsync(token);
        await SendAsync(first, 1, token);
        await using var remoteFirst = (QuicSessionConnection)await listener.AcceptAsync(token);
        await ReceiveAsync(remoteFirst, 1, token);

        await using var second = (QuicSessionConnection)await factory.ConnectAsync(token);
        await SendAsync(second, 2, token);
        await using var remoteSecond = (QuicSessionConnection)await listener.AcceptAsync(token);
        await ReceiveAsync(remoteSecond, 2, token);
        if (first.PhysicalConnectionId != second.PhysicalConnectionId ||
            remoteFirst.PhysicalConnectionId != remoteSecond.PhysicalConnectionId ||
            first.StreamId != remoteFirst.StreamId || second.StreamId != remoteSecond.StreamId ||
            first.StreamId == second.StreamId || factory.ConnectionsOpened != 1 || listener.ConnectionsAccepted != 1)
            throw new InvalidDataException("Expected two distinct streams on one QUIC connection.");
        foreach (var stream in new[] { first, second, remoteFirst, remoteSecond })
        {
            if (stream.SslProtocol != SslProtocols.Tls13 ||
                stream.NegotiatedProtocol != new SslApplicationProtocol("sharplink-v2-exp1"))
                throw new InvalidDataException("TLS or ALPN negotiation failed.");
        }

        // Keep a pending read on the first stream while exercising the second.
        var pending = remoteFirst.Input.ReadAsync(token);
        await SendAsync(remoteSecond, 3, token);
        await ReceiveAsync(second, 3, token);
        first.Abort();
        try
        {
            var data = await pending;
            remoteFirst.Input.AdvanceTo(data.Buffer.End);
            throw new InvalidDataException("Reset was not observed by the peer.");
        }
        catch (QuicException ex) when (ex.QuicError == QuicError.StreamAborted)
        {
        }
        await Task.WhenAll(first.DisposeAsync().AsTask(), first.DisposeAsync().AsTask());
        await remoteFirst.DisposeAsync();

        // Even closing both owners cannot tear down a stream transferred before drain.
        await listener.DisposeAsync();
        await factory.DisposeAsync();
        await SendAsync(second, 4, token);
        await ReceiveAsync(remoteSecond, 4, token);
        await SendAsync(remoteSecond, 5, token);
        await ReceiveAsync(second, 5, token);
        Console.WriteLine($"QUIC_STREAM_PASS tls={second.SslProtocol} alpn={second.NegotiatedProtocol} " +
            $"streams={first.StreamId},{second.StreamId}");
    }

    private static async Task SendAsync(ITransportConnection session, byte value, CancellationToken token)
    {
        var result = await session.Output.WriteAsync(new byte[] { value }, token);
        if (result.IsCanceled || result.IsCompleted)
            throw new IOException("Unexpected early write termination.");
    }

    private static async Task ReceiveAsync(ITransportConnection session, byte expected, CancellationToken token)
    {
        var result = await session.Input.ReadAsync(token);
        try
        {
            if (result.IsCanceled || result.Buffer.Length != 1 || result.Buffer.FirstSpan[0] != expected)
                throw new InvalidDataException("Unexpected stream data.");
        }
        finally
        {
            session.Input.AdvanceTo(result.Buffer.End);
        }
    }
}
