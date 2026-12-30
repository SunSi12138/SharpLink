using System.Collections;
using System.Collections.Generic;
using System.Net;
using System.Net.Security;
using System.Reflection;
using System.Security.Authentication;
using System.Threading;
using SharpLink.Client;
using SharpLink.Server;

namespace SharpLink.UnitTests.Builder;

public sealed partial class BuildPlanBuilderTests
{
    [Test]
    public async Task ServerBuilderShouldStayConsumedAfterSuccessAndFailure()
    {
        foreach (var builder in new[]
                 {
                     typeof(SharpLinkClientBuilder), typeof(SharpLinkMultiClusterClientBuilder),
                     typeof(SharpLinkServerBuilder)
                 })
        {
            Ensure(builder.IsPublic && builder.IsSealed && builder.GetConstructors().Length == 0,
                $"{builder.Name} must be sealed and publicly created through Create().");
        }

        var successfulTransport = new TrackingServerListener();
        var successfulBuilder = CreateServerBuilder().UseTransport(successfulTransport);
        await using var server = successfulBuilder.Build();

        EnsureConsumed(() => _ = successfulBuilder.Build());
        EnsureConsumed(() => successfulBuilder.UseHeartbeat(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)));

        var failedTransport = new TrackingServerListener();
        var failedBuilder = CreateServerBuilder()
            .UseTransport(failedTransport)
            .RequireAuthentication();
        var failure = Capture(() => _ = failedBuilder.Build());

        Ensure(failure is InvalidOperationException &&
               failure.Message == "RequireAuthentication needs an ISharpLinkServerAuthenticator.",
            "server Compile failure must preserve the configuration error");
        Ensure(failedTransport.DisposeCount == 1,
            "server Compile failure must release its configured listener once");
        EnsureConsumed(() => _ = failedBuilder.Build());
        EnsureConsumed(() => failedBuilder.UseTransport(new TrackingServerListener()));
    }

    [Test]
    public async Task TcpDefaultsShouldBindLoopbackAndAllowSecureBuild()
    {
        var builder = CreateServerBuilder().UseTcp(0);

        var bound = builder.Transport!.LocalEndPoint as IPEndPoint;
        Ensure(bound is not null && bound.Address.Equals(IPAddress.Loopback),
            "UseTcp(port) must bind loopback by default.");

        await using var server = builder.Build();
        Ensure(server is not null, "loopback plaintext TCP must build by default.");

        // #805: the typed Server overloads remain viable without string-IP APIs.
        var typedBuilder = CreateServerBuilder().UseTcp(0, IPAddress.Loopback);
        var typedAddress = typedBuilder.Transport!.LocalEndPoint as IPEndPoint;
        Ensure(typedAddress is not null && typedAddress.Address.Equals(IPAddress.Loopback),
            "typed IPAddress TCP overload must preserve loopback binding");
        await using var typedServer = typedBuilder.Build();
        Ensure(typedServer is not null, "typed IPAddress TCP must still build");

        var tlsOptions = new SslServerAuthenticationOptions
        {
            ServerCertificateSelectionCallback = static (_, _) => null!
        };
        var typedTlsBuilder = CreateServerBuilder()
            .UseTcp(0, tlsOptions, IPAddress.Loopback, tlsHandshakeTimeout: TimeSpan.FromSeconds(2));
        var tlsAddress = typedTlsBuilder.Transport!.LocalEndPoint as IPEndPoint;
        Ensure(tlsAddress is not null && tlsAddress.Address.Equals(IPAddress.Loopback),
            "typed TLS Server TCP overload must preserve loopback binding");
        await using var typedTlsServer = typedTlsBuilder.Build();
        Ensure(typedTlsServer is not null, "typed IPAddress TLS must still build");
    }

    [Test]
    public async Task InvalidServerTlsTimeoutShouldFailBeforeBindingAndLeaveBuilderReusable()
    {
        var tlsOptions = new SslServerAuthenticationOptions
        {
            ServerCertificateSelectionCallback = static (_, _) => null!
        };
        using var supplied = CreateServerBuilder().UseTransport(new SocketServerTransportListener(
            new IPEndPoint(IPAddress.Loopback, 0), tlsOptions: tlsOptions, tlsHandshakeTimeout: TimeSpan.FromSeconds(2)));
        var occupied = (IPEndPoint)supplied.Transport!.LocalEndPoint!;
        await using var owner = supplied.Build();

        // Keep the port occupied so a premature bind would report a socket error instead.
        using var builder = CreateServerBuilder();
        var invalidTimeout = Capture(() =>
            builder.UseTcp(occupied.Port, tlsOptions, tlsHandshakeTimeout: TimeSpan.Zero));
        Ensure(invalidTimeout is ArgumentOutOfRangeException && builder.Transport is null,
            "UseTcp must reject an invalid TLS timeout before binding or adopting a listener.");
        var invalidExternalTimeout = Capture(() => _ = new SocketServerTransportListener(
            occupied, tlsOptions: tlsOptions, tlsHandshakeTimeout: TimeSpan.MaxValue));
        Ensure(invalidExternalTimeout is ArgumentOutOfRangeException,
            "A supplied listener must validate the TLS timeout before binding.");

        builder.UseTcp(0, tlsOptions);
        Ensure(builder.Transport is SocketServerTransportListener { UsesTls: true },
            "The same builder must accept a valid TLS listener after the rejected timeout.");
        await using var server = builder.Build();
    }

    [Test]
    public void Ipv4MappedLoopbackShouldBeTreatedAsLoopback()
    {
        var isLoopback = typeof(SharpLinkServerBuilder).GetMethod(
            "IsLoopback",
            BindingFlags.NonPublic | BindingFlags.Static)!;
        var mappedLoopback = IPAddress.Parse("::ffff:127.0.0.1");

        Ensure((bool)isLoopback.Invoke(null, [mappedLoopback])!,
            "IPv4-mapped loopback addresses must not require network-exposure opt-ins.");
    }

    [Test]
    public void NonLoopbackPlaintextShouldRequireExplicitOptIn()
    {
        var failure = Capture(() => CreateServerBuilder()
            .UseTcp(0, IPAddress.Any)
            .Build());

        Ensure(failure is InvalidOperationException &&
               failure.Message.Contains("AllowUnencrypted()", StringComparison.Ordinal),
            "non-loopback plaintext TCP must require AllowUnencrypted.");
    }

    [Test]
    public async Task NonLoopbackPlaintextShouldBuildAfterExplicitOptIn()
    {
        var unencryptedBuilder = CreateServerBuilder()
            .UseTcp(0, IPAddress.Any)
            .AllowUnencrypted()
            .AllowUnauthenticated();
        await using var unencryptedServer = unencryptedBuilder.Build();

        Ensure(unencryptedServer is not null,
            "AllowUnencrypted plus AllowUnauthenticated must be accepted for non-loopback plaintext TCP.");
    }

    [Test]
    public async Task NonLoopbackTlsShouldBuildWithoutLoweringEncryption()
    {
        var tlsOptions = new SslServerAuthenticationOptions
        {
            ServerCertificateSelectionCallback = static (_, _) => null!
        };

        var failure = Capture(() => CreateServerBuilder()
            .UseTransport(new SocketServerTransportListener(new IPEndPoint(IPAddress.Any, 0), tlsOptions: tlsOptions))
            .Build());
        Ensure(failure is InvalidOperationException &&
               failure.Message.Contains("AllowUnauthenticated()", StringComparison.Ordinal),
            "A supplied non-loopback TLS listener must still require authentication or an explicit opt-in.");

        var builder = CreateServerBuilder()
            .UseTcp(0, tlsOptions, IPAddress.Any)
            .AllowUnauthenticated();

        await using var server = builder.Build();
        Ensure(server is not null, "non-loopback TLS must only require authentication opt-in.");
    }

    [Test]
#pragma warning disable SYSLIB0040
    public void NonLoopbackTlsWithNoEncryptionShouldRequireUnencryptedOptIn()
    {
        var tlsOptions = new SslServerAuthenticationOptions
        {
            ServerCertificateSelectionCallback = static (_, _) => null!,
            EncryptionPolicy = EncryptionPolicy.NoEncryption
        };

        var failure = Capture(() => CreateServerBuilder()
            .UseTcp(0, tlsOptions, IPAddress.Any)
            .AllowUnauthenticated()
            .Build());

        Ensure(failure is InvalidOperationException &&
               failure.Message.Contains("AllowUnencrypted()", StringComparison.Ordinal),
            "NULL-cipher TLS must be treated as plaintext and require AllowUnencrypted.");
    }
#pragma warning restore SYSLIB0040

    [Test]
    public async Task EphemeralTcpShouldKeepTheOriginalAnyAddressEndpoint()
    {
        foreach (var external in new[] { false, true })
        {
            using var builder = CreateServerBuilder();
            var listener = external
                ? new SocketServerTransportListener(new IPEndPoint(IPAddress.Any, 0))
                : builder.UseTcp(0, IPAddress.Any).Transport!;
            var bound = listener.LocalEndPoint as IPEndPoint;
            var port = bound?.Port ?? 0;
            if (external)
                builder.UseTransport(listener);
            Ensure(bound is not null && port != 0 && bound.Address.Equals(IPAddress.Any),
                "Both supplied and built-in TCP listeners must bind to Any immediately.");

            builder.AllowUnencrypted().AllowUnauthenticated();
            Ensure(ReferenceEquals(listener, builder.Transport),
                "The builder must keep the configured listener.");

            await using var server = builder.Build();
            Ensure(server is not null, "ephemeral Any-address TCP must build after explicit opt-ins.");
            Ensure(listener.LocalEndPoint is IPEndPoint endpoint &&
                   endpoint.Port == port && endpoint.Address.Equals(IPAddress.Any),
                "Building the server must preserve the original address and assigned port.");
        }
    }
}
