using System.Net.Sockets;
using SharpLink.Runtime;

namespace SharpLink.Transport.Quic.Tests;

internal static class TransportCases
{
    internal static async Task RunAsync(TestCertificates certs, CancellationToken token)
    {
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
        Smoke.Progress($"{name} accept");
        var pending = AcceptAsync(server, token);
        Smoke.Progress($"{name} connect");
        await using var caller = await client.ConnectAsync(token);
        ReadOnlyMemory<byte>[] segments = [new byte[] { 1 }, default, new byte[] { 2, 3 }];
        try
        {
            await caller.WriteBatchAsync(segments, 2, token);
            throw new InvalidDataException("An oversized batch was submitted.");
        }
        catch (SharpLinkException failure) when (failure.Code == SharpLinkErrorCode.ResourceExhausted) { }
        Smoke.Progress($"{name} batch");
        // QUIC exposes the accepted stream after the first write. Windows pipe
        // flushes may wait for the peer to drain it. Drive both halves concurrently.
        var writing = Task.Run(async () => await caller.WriteBatchAsync(segments, 3, token), token);
        Smoke.Progress($"{name} await peer");
        await using var remote = await pending.WaitAsync(token);
        Smoke.Progress($"{name} read");
        await ReadExactlyAsync(remote, new byte[] { 1, 2, 3 }, token);
        var flush = await writing.WaitAsync(token);
        if (flush.IsCanceled || flush.IsCompleted) throw new InvalidDataException("Premature flush termination.");
        Smoke.Progress($"{name} release listener");
        await server.DisposeAsync();
        Smoke.Progress($"{name} release factory");
        await client.DisposeAsync();
        Smoke.Progress($"{name} reply");
        foreach (var value in new byte[] { 42, 8, 16, 32 })
        {
            await ReplyAsync(remote, caller, value, token);
        }
        Smoke.Progress($"{name} half-close");
        if (caller is IHalfCloseTransport half)
        {
            var finishing = Task.Run(async () => await half.CompleteWritesAsync(token), token);
            var end = await remote.Input.ReadAsync(token);
            var closed = end.IsCompleted && end.Buffer.IsEmpty;
            remote.Input.AdvanceTo(end.Buffer.End);
            if (!closed) throw new InvalidDataException("Missing half-close.");
            await finishing.WaitAsync(token);
            await ReplyAsync(remote, caller, 9, token);
        }
        Smoke.Progress($"{name} release caller");
        await caller.DisposeAsync();
        Smoke.Progress($"{name} release peer");
        await remote.DisposeAsync();
        Console.WriteLine($"TRANSPORT_PASS backend={name} mode=in-process");
    }

    private static async Task ReplyAsync(ITransportConnection remote, ITransportConnection caller, byte value, CancellationToken token)
    {
        var reading = Task.Run(() => ReadExactlyAsync(caller, new[] { value }, token), token);
        var flush = await remote.Output.WriteAsync(new[] { value }, token);
        if (flush.IsCanceled || flush.IsCompleted) throw new InvalidDataException("Premature reply termination.");
        await reading.WaitAsync(token);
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
