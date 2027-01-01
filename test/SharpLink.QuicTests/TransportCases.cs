using System.Net.Sockets;
using SharpLink.Runtime;

namespace SharpLink.Transport.Quic.Tests;

internal static partial class TransportCases
{
    internal static async Task RunAsync(TestCertificates certs, CancellationToken token)
    {
        var sharedMemory = await ProbeSharedMemoryAsync();
        // Each terminal case needs a fresh carrier (and its own anonymous pipe offer).
        foreach (var pressure in new[] { Pressure.CancelBatch, Pressure.DisconnectBatch, Pressure.Race })
        {
            await RunProcessMatrixAsync(certs, pressure, sharedMemory, token);
            await RunLocalMatrixAsync(certs, pressure, sharedMemory, token);
        }
    }

    // Only the mapping probe can declare the backend unsupported. Once it
    // succeeds, every transport case must pass, including child-process cases.
    private static async Task<bool> ProbeSharedMemoryAsync()
    {
        const int capacity = SharedMemoryTransportOptions.MinCapacityPerDirectionBytes;
        var nonce = System.Security.Cryptography.RandomNumberGenerator.GetBytes(SharedMemoryLayout.NonceBytes);
        try
        {
            await using var owner = SharedMemoryMapping.CreateServer(capacity, nonce, out var path);
            await using var client = SharedMemoryMapping.OpenClient(path, capacity, nonce);
            return true;
        }
        catch (PlatformNotSupportedException error)
        {
            Console.WriteLine($"UNSUPPORTED backend=shared-memory mode=separate-process reason={error.Message}");
            Console.WriteLine($"UNSUPPORTED backend=shared-memory mode=in-process reason={error.Message}");
            return false;
        }
    }

    private static async Task RunLocalMatrixAsync(TestCertificates certs, Pressure pressure,
        bool sharedMemory, CancellationToken token)
    {
        var name = $"sl-{Guid.NewGuid():N}";
        var tcp = new SocketServerTransportListener(new IPEndPoint(IPAddress.Loopback, 0), options: TcpWindow(pressure));
        await ExerciseAsync("tcp", tcp, new SocketClientTransportFactory(tcp.LocalEndPoint!, TcpWindow(pressure)), pressure, token);
        var tls = new SocketServerTransportListener(new IPEndPoint(IPAddress.Loopback, 0),
            options: TcpWindow(pressure),
            tlsOptions: new SslServerAuthenticationOptions { ServerCertificate = certs.Server, EnabledSslProtocols = SslProtocols.Tls13 });
        await ExerciseAsync("tls", tls, new SocketClientTransportFactory(tls.LocalEndPoint!, TcpWindow(pressure),
            tlsOptions: TestCertificates.ClientTls(certs.Root)), pressure, token);
        if (Socket.OSSupportsUnixDomainSockets)
        {
            var path = new UnixDomainSocketEndPoint(Path.Combine(Path.GetTempPath(), name));
            await ExerciseAsync("uds", new SocketServerTransportListener(path), new SocketClientTransportFactory(path), pressure, token);
        }
        else if (pressure == Pressure.Race) Console.WriteLine("UNSUPPORTED Unix-domain sockets are unavailable.");
        await ExerciseAsync("pipe", new NamedPipeServerTransportListener(name), new NamedPipeClientTransportFactory(name), pressure, token);
        var listener = new AnonymousPipeServerTransportListener();
        using var offer = await listener.AllocateAsync(token);
        await ExerciseAsync("anonymous", listener, offer.CreateLocalClientTransportFactory(), pressure, token);
        if (sharedMemory)
            await ExerciseAsync("shared-memory", new SharedMemoryServerTransportListener(name),
                new SharedMemoryClientTransportFactory(name), pressure, token);

        // Program exercises the race on its existing authenticated QUIC listener.
        if (pressure != Pressure.Race && QuicNodeExtensions.IsSupported)
        {
            var quic = await QuicServerTransportListener.ListenAsync(new IPEndPoint(IPAddress.Loopback, 0), certs.Server, token);
            await ExerciseAsync("quic", quic, new QuicClientTransportFactory((IPEndPoint)quic.LocalEndPoint, "localhost",
                new() { PrivateRoot = certs.Root }), pressure, token);
        }
    }

    internal static Task ExerciseAsync(string name, IServerTransportListener listener,
        IClientTransportFactory factory, CancellationToken token) =>
        ExerciseAsync(name, listener, factory, Pressure.Race, token);

    private static async Task ExerciseAsync(string name, IServerTransportListener listener,
        IClientTransportFactory factory, Pressure pressure, CancellationToken token)
    {
        await using var server = listener;
        await using var client = factory;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Smoke.Progress($"{name} in-process {pressure}");
        var peer = Task.Run(() => RunCallerAsync(client, pressure, () =>
        {
            held.TrySetResult();
            return resume.Task.WaitAsync(lifetime.Token);
        }, lifetime.Token), lifetime.Token);
        try
        {
            var exercise = RunServerAsync(server, pressure, held.Task, () => resume.TrySetResult(), lifetime.Token);
            await JoinAsync(exercise, peer, lifetime);
        }
        finally { await lifetime.CancelAsync(); }
        if (pressure == Pressure.Race) Passed(name, "in-process");
    }

    private static async Task<ITransportConnection> AcceptAsync(IServerTransportListener listener, CancellationToken token)
    {
        var connection = await listener.AcceptAsync(token);
        try
        {
            // Socket accept deliberately returns before TLS to let the host enforce its handshake budget.
            if (connection is ITransportSecurityHandshake tls)
                await tls.AuthenticateAsync(token);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private static async Task ReadExactlyAsync(ITransportConnection connection, byte[] expected, CancellationToken token)
    {
        var offset = 0;
        while (offset < expected.Length)
        {
            var read = await connection.Input.ReadAsync(token);
            try
            {
                foreach (var segment in read.Buffer)
                {
                    if (segment.Length > expected.Length - offset ||
                        !segment.Span.SequenceEqual(expected.AsSpan(offset, segment.Length)))
                        throw new InvalidDataException("Unexpected, reordered or replayed bytes.");
                    offset += segment.Length;
                }
                if (read.IsCanceled || read.IsCompleted && offset < expected.Length)
                    throw new EndOfStreamException();
            }
            finally { connection.Input.AdvanceTo(read.Buffer.End); }
        }
    }
}
