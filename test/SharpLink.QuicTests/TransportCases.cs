using System.Net.Sockets;
using SharpLink.Runtime;

namespace SharpLink.Transport.Quic.Tests;

internal static partial class TransportCases
{
    internal static async Task RunAsync(TestCertificates certs, CancellationToken token)
    {
        await RunProcessMatrixAsync(certs, token);
        var name = $"sl-{Guid.NewGuid():N}";
        var tcp = new SocketServerTransportListener(new IPEndPoint(IPAddress.Loopback, 0));
        await ExerciseAsync("tcp", tcp, new SocketClientTransportFactory(tcp.LocalEndPoint!), token);
        var tls = new SocketServerTransportListener(new IPEndPoint(IPAddress.Loopback, 0),
            tlsOptions: new SslServerAuthenticationOptions { ServerCertificate = certs.Server, EnabledSslProtocols = SslProtocols.Tls13 });
        await ExerciseAsync("tls", tls, new SocketClientTransportFactory(tls.LocalEndPoint!,
            tlsOptions: TestCertificates.ClientTls(certs.Root)), token);
        if (Socket.OSSupportsUnixDomainSockets)
        {
            var path = new UnixDomainSocketEndPoint(Path.Combine(Path.GetTempPath(), name));
            await ExerciseAsync("uds", new SocketServerTransportListener(path), new SocketClientTransportFactory(path), token);
        }
        else Console.WriteLine("UNSUPPORTED Unix-domain sockets are unavailable.");
        await ExerciseAsync("pipe", new NamedPipeServerTransportListener(name), new NamedPipeClientTransportFactory(name), token);
        var listener = new AnonymousPipeServerTransportListener();
        using var offer = await listener.AllocateAsync(token);
        await ExerciseAsync("anonymous", listener, offer.CreateLocalClientTransportFactory(), token);
        try
        {
            await ExerciseAsync("shared-memory", new SharedMemoryServerTransportListener(name),
                new SharedMemoryClientTransportFactory(name), token);
        }
        catch (PlatformNotSupportedException unsupported)
        {
            Console.WriteLine($"UNSUPPORTED shared-memory: {unsupported.Message}");
        }
    }

    internal static async Task ExerciseAsync(string name, IServerTransportListener listener,
        IClientTransportFactory factory, CancellationToken token)
    {
        await using var server = listener;
        await using var client = factory;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var close = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Smoke.Progress($"{name} in-process");
        var peer = Task.Run(() => RunCallerAsync(client, () =>
        {
            held.TrySetResult();
            return close.Task.WaitAsync(lifetime.Token);
        }, lifetime.Token), lifetime.Token);
        try
        {
            var exercise = RunServerAsync(server, held.Task, () => close.TrySetResult(), lifetime.Token);
            await JoinAsync(exercise, peer, lifetime);
        }
        finally { await lifetime.CancelAsync(); }
        Passed(name, "in-process");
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
