
using System.IO;

namespace SharpLink.Server;

/// <summary>Provides built-in server transport configuration extensions.</summary>
public static class TransportExtensions
{
    extension(SharpLinkServerBuilder builder)
    {
        /// <summary>Listens on a local or Windows named pipe.</summary>
        /// <param name="name">The logical pipe name.</param>
        /// <param name="configure">Optional named-pipe options, such as allowing cross-user access.</param>
        public SharpLinkServerBuilder UseNamedPipe(
            string name,
            Action<NamedPipeTransportOptions>? configure = null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            var options = new NamedPipeTransportOptions();
            configure?.Invoke(options);
            return builder.UseTransport(new NamedPipeServerTransportListener(
                name,
                NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte,
                options.ToPipeOptions()));
        }

        /// <summary>Listens on the loopback TCP endpoint without TLS.</summary>
        public SharpLinkServerBuilder UseTcp(int port, int backlog = 512)
        {
            ValidateTcpPort(port);
            ValidateBacklog(backlog);

            var endPoint = new IPEndPoint(IPAddress.Loopback, port);
            return UseBoundSocket(builder, endPoint, backlog);
        }

        /// <summary>Listens on a TCP endpoint without TLS.</summary>
        public SharpLinkServerBuilder UseTcp(int port, IPAddress address, int backlog = 512)
        {
            ArgumentNullException.ThrowIfNull(address);
            ValidateTcpPort(port);
            ValidateBacklog(backlog);

            var endPoint = new IPEndPoint(address, port);
            return UseBoundSocket(builder, endPoint, backlog);
        }

        /// <summary>Uses loopback TCP with TLS completed before the SharpLink protocol handshake.</summary>
        public SharpLinkServerBuilder UseTcp(
            int port,
            SslServerAuthenticationOptions tlsOptions,
            int backlog = 512,
            TimeSpan? tlsHandshakeTimeout = null)
        {
            ArgumentNullException.ThrowIfNull(tlsOptions);
            ValidateTcpPort(port);
            ValidateBacklog(backlog);

            var endPoint = new IPEndPoint(IPAddress.Loopback, port);
            return UseBoundSocket(builder, endPoint, backlog, tlsOptions, tlsHandshakeTimeout);
        }

        /// <summary>Uses TCP with TLS completed before the SharpLink protocol handshake.</summary>
        public SharpLinkServerBuilder UseTcp(
            int port,
            SslServerAuthenticationOptions tlsOptions,
            IPAddress address,
            int backlog = 512,
            TimeSpan? tlsHandshakeTimeout = null)
        {
            ArgumentNullException.ThrowIfNull(tlsOptions);
            ArgumentNullException.ThrowIfNull(address);
            ValidateTcpPort(port);
            ValidateBacklog(backlog);

            var endPoint = new IPEndPoint(address, port);
            return UseBoundSocket(builder, endPoint, backlog, tlsOptions, tlsHandshakeTimeout);
        }

        /// <summary>Listens on a Unix-domain socket.</summary>
        public SharpLinkServerBuilder UseUds(string socketPath, int backlog = 512)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(socketPath);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(backlog);

            var endPoint = new UnixDomainSocketEndPoint(socketPath);
            return UseBoundSocket(builder, endPoint, backlog);
        }

        /// <summary>Creates a one-client anonymous-pipe listener and handle offer.</summary>
        public SharpLinkServerBuilder UseAnonymousPipe()
        {
            return builder.UseTransport(new AnonymousPipeServerTransportListener());
        }

        /// <summary>Uses an explicit same-user, same-machine shared-memory transport.</summary>
        public SharpLinkServerBuilder UseSharedMemory(
            string name,
            Action<SharedMemoryTransportOptions>? configure = null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            var options = new SharedMemoryTransportOptions();
            configure?.Invoke(options);
            options.Validate();
            return builder.UseTransport(new SharedMemoryServerTransportListener(name, options));
        }

        private static void ValidateTcpPort(int port)
        {
            if (port is < IPEndPoint.MinPort or > IPEndPoint.MaxPort)
                throw new ArgumentOutOfRangeException(nameof(port));
        }

        private static void ValidateBacklog(int backlog)
            => ArgumentOutOfRangeException.ThrowIfNegativeOrZero(backlog);
    }

    private static SharpLinkServerBuilder UseBoundSocket(
        SharpLinkServerBuilder builder, EndPoint endPoint, int backlog,
        SslServerAuthenticationOptions? tlsOptions = null, TimeSpan? tlsHandshakeTimeout = null)
    {
        // Construction binds immediately. Only a successful UseTransport transfers
        // this listener to the builder. Direct callers retain rejected instances.
        var listener = new SocketServerTransportListener(
            endPoint, backlog, tlsOptions: tlsOptions, tlsHandshakeTimeout: tlsHandshakeTimeout);
        try { return builder.UseTransport(listener); }
        catch (Exception failure)
        {
            try { SharpLinkAsyncCleanup.DisposeSynchronously(listener); }
            catch (Exception cleanup) { failure.Data["SharpLink.SocketListenerCleanup"] = cleanup; }
            throw;
        }
    }
}
