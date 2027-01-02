using System.Net.Sockets;

namespace SharpLink.Transport.Quic.Tests;

internal static partial class Smoke
{
    private static async Task<int> VerifyQuicUnavailableAsync(CancellationToken token)
    {
        var client = QuicConnection.IsSupported;
        var server = QuicListener.IsSupported;
        var combined = QuicNodeExtensions.IsSupported;
        Console.WriteLine($"QUIC_CAPABILITY runtime={Environment.Version} platform={Environment.OSVersion} " +
            $"QuicConnection={client} QuicListener={server} QuicNodeExtensions={combined}");
        if (client || server || combined)
        {
            Console.Error.WriteLine("QUIC_UNAVAILABLE_NOT_APPLICABLE requires both native QUIC capabilities to be false.");
            return 2;
        }

        using var certs = new TestCertificates();
        var options = new QuicTransportOptions { PrivateRoot = certs.Root };
        // Keep TCP listening throughout. A fallback listener cannot bind, and a fallback dial
        // would leave a connection queued even if startup subsequently failed.
        using var tcp = new TcpListener(IPAddress.Loopback, 0) { ExclusiveAddressUse = true };
        IPEndPoint address;
        using (var udp = ReserveUdp(tcp, out address))
        {
            await ExpectUnavailableAsync("QuicClientTransportFactory",
                () => ValueTask.FromResult(new QuicClientTransportFactory(address, "localhost", options)));
            await VerifyFailedStartupAsync("DialQuic",
                SharpLinkNode.CreateBuilder().DialQuic("quic", address, "localhost", options));
            if (udp.Client.Poll(0, SelectMode.SelectRead))
                throw new InvalidDataException("An unsupported dial sent a datagram to the peer.");
        }

        await ExpectUnavailableAsync("QuicServerTransportListener.ListenAsync",
            () => QuicServerTransportListener.ListenAsync(address, certs.Server, token));
        VerifyUdpReleased();
        await VerifyFailedStartupAsync("ListenQuic",
            SharpLinkNode.CreateBuilder().ListenQuic("quic", address, certs.Server), VerifyUdpReleased);
        if (tcp.Pending()) throw new InvalidDataException("An unsupported QUIC endpoint connected over TCP.");
        if (!certs.Server.HasPrivateKey || certs.Root.RawData.Length == 0)
            throw new InvalidDataException("A failed endpoint consumed a caller-owned certificate.");

        Console.WriteLine("QUIC_UNAVAILABLE_PASS");
        return 0;

        void VerifyUdpReleased()
        {
            using var probe = new UdpClient(address);
        }

        async Task VerifyFailedStartupAsync(string operation, SharpLinkNodeBuilder builder, Action? checkPort = null)
        {
            var connected = 0;
            await using var node = builder.AllowAnonymous("quic").OnPeerConnected(_ =>
            {
                Interlocked.Increment(ref connected);
                return default;
            }).Build();
            if (node.State != NodeState.Created || node.Fault != null)
                throw new InvalidDataException($"{operation} failed before startup.");
            checkPort?.Invoke();
            PlatformNotSupportedException? failure = null;
            for (var attempt = 1; attempt <= 2; attempt++)
            {
                try
                {
                    await node.StartAsync(token);
                    throw new InvalidDataException($"{operation} started on an unsupported platform.");
                }
                catch (PlatformNotSupportedException error)
                {
                    failure ??= error;
                    if (node.State != NodeState.Faulted || !ReferenceEquals(node.Fault, failure) ||
                        !ReferenceEquals(error, failure) || node.Peers.Sessions.Count != 0)
                        throw new InvalidDataException($"{operation} did not preserve the startup failure.", error);
                    Progress($"{operation} StartAsync attempt={attempt} {error.GetType().Name}");
                }
                checkPort?.Invoke();
            }
            await node.DisposeAsync();
            checkPort?.Invoke();
            if (Volatile.Read(ref connected) != 0)
                throw new InvalidDataException($"{operation} admitted a peer before disposal.");
        }
    }

    private static UdpClient ReserveUdp(TcpListener tcp, out IPEndPoint address)
    {
        // The ephemeral TCP port may already be occupied on UDP. Only retry the initial reservation.
        for (var attempt = 1; ; attempt++)
        {
            tcp.Start();
            address = (IPEndPoint)tcp.LocalEndpoint;
            try { return new UdpClient(address); }
            catch (SocketException error) when (error.SocketErrorCode == SocketError.AddressAlreadyInUse && attempt < 5)
            {
                tcp.Stop();
            }
        }
    }

    private static async Task ExpectUnavailableAsync<T>(string operation, Func<ValueTask<T>> open)
        where T : IAsyncDisposable
    {
        T transport;
        try { transport = await open(); }
        catch (PlatformNotSupportedException error)
        {
            Progress($"{operation} {error.GetType().Name}");
            return;
        }
        await transport.DisposeAsync();
        throw new InvalidDataException($"{operation} returned a transport on an unsupported platform.");
    }
}
