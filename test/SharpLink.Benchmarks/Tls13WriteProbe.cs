using System;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using SharpLink.Abstractions;
using SharpLink.Client;
using SharpLink.Runtime;
using SharpLink.Server;

namespace SharpLink.Benchmarks;

// Only the diagnostic process installs a Meter listener and injects an observing SslStream.
// Bytes enter SslStream as plaintext. The counts say nothing about TLS records or socket sends.
internal sealed class Tls13WriteProbe : IDisposable
{
    private readonly Counts _batches = new();
    private readonly Counts _client = new();
    private readonly Counts _server = new();
    private readonly MeterListener _meter = new();

    internal void Configure(SharpLinkServerBuilder server, SharpLinkClientBuilder client,
        SslServerAuthenticationOptions serverOptions, SslClientAuthenticationOptions clientOptions)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        server.UseTransport(new Listener(listener, TlsAuthenticationOptionsSnapshot.Clone(serverOptions)!, _server));
        client.UseTransport(new Factory(listener.LocalEndpoint, TlsAuthenticationOptionsSnapshot.Clone(clientOptions)!, _client));
    }

    // Start after warmup and a physical drain. Both pumps must be idle again before Capture.
    internal void Start()
    {
        _client.Reset();
        _server.Reset();
        _meter.InstrumentPublished = (instrument, listener) =>
        {
            if (ReferenceEquals(instrument.Meter, SharpLinkTelemetry.Meter) &&
                instrument.Name == "sharplink.transport.bytes.sent")
                listener.EnableMeasurementEvents(instrument);
        };
        _meter.SetMeasurementEventCallback<long>((_, size, _, _) => _batches.Add(size));
        _meter.Start();
    }

    internal object Capture()
    {
        var batches = _batches.Snapshot();
        var client = _client.Snapshot();
        var server = _server.Snapshot();
        if (batches.Calls == 0 || client.Calls == 0 || server.Calls == 0 ||
            batches.Bytes != client.Bytes + server.Bytes)
            throw new InvalidOperationException("Non-empty pump batches and observed SslStream writes disagree on bytes.");
        return new
        {
            pumpBatches = batches,
            clientSslStreamWriteAsync = client,
            serverSslStreamWriteAsync = server
        };
    }

    public void Dispose() => _meter.Dispose();

    private sealed class Counts
    {
        private long _calls;
        private long _bytes;
        private long _small;

        internal void Add(long size)
        {
            Interlocked.Increment(ref _calls);
            Interlocked.Add(ref _bytes, size);
            if (size <= 256)
                Interlocked.Increment(ref _small);
        }

        internal void Reset() => (_calls, _bytes, _small) = (0, 0, 0);

        internal Sample Snapshot() => new(Volatile.Read(ref _calls), Volatile.Read(ref _bytes), Volatile.Read(ref _small));
    }

    private readonly record struct Sample(long Calls, long Bytes, long AtMost256Bytes);

    private sealed class ObservedSslStream(NetworkStream network, Counts counts) : SslStream(network)
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            counts.Add(buffer.Length);
            return base.WriteAsync(buffer, cancellationToken);
        }
    }

    // Use the same TLS connection, handshake, timeout, output writer and cleanup as UseTcp.
    // Only the benchmark knows about the constructor taking an already-created SslStream.
    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    private static extern TlsStreamTransportConnection CreateConnection(SslStream stream,
        SslClientAuthenticationOptions? client, SslServerAuthenticationOptions? server,
        TimeSpan timeout, EndPoint? localEndPoint, EndPoint? remoteEndPoint);

    private static TlsStreamTransportConnection Wrap(Socket socket, Counts counts,
        SslClientAuthenticationOptions? client, SslServerAuthenticationOptions? server)
    {
        var stream = new ObservedSslStream(new NetworkStream(socket, ownsSocket: true), counts);
        try
        {
            return CreateConnection(stream, client, server, TlsAuthenticationOptionsSnapshot.ValidateTimeout(null),
                socket.LocalEndPoint, socket.RemoteEndPoint);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private sealed class Listener(TcpListener listener, SslServerAuthenticationOptions options, Counts counts)
        : IServerTransportListener
    {
        public EndPoint LocalEndPoint { get; } = listener.LocalEndpoint;

        public async ValueTask<ITransportConnection> AcceptAsync(CancellationToken cancellationToken = default)
        {
            var socket = await listener.AcceptSocketAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                SocketTransportSocketFactory.ApplyOptions(socket, new SocketTransportOptions());
                return Wrap(socket, counts, null, options);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        public ValueTask DisposeAsync()
        {
            listener.Stop();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Factory(EndPoint endpoint, SslClientAuthenticationOptions options, Counts counts)
        : IClientTransportFactory
    {
        public async ValueTask<ITransportConnection> ConnectAsync(CancellationToken cancellationToken = default)
        {
            var socket = SocketTransportSocketFactory.Create(endpoint);
            try
            {
                SocketTransportSocketFactory.ApplyOptions(socket, new SocketTransportOptions());
                await socket.ConnectAsync(endpoint, cancellationToken).ConfigureAwait(false);
                var connection = Wrap(socket, counts, options, null);
                try
                {
                    await connection.AuthenticateAsync(cancellationToken).ConfigureAwait(false);
                    return connection;
                }
                catch
                {
                    await connection.DisposeAsync().ConfigureAwait(false);
                    throw;
                }
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
