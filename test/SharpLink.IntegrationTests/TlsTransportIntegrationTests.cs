using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using SharpLink.Testing;

namespace SharpLink.IntegrationTests;

public class TlsTransportIntegrationTests
{
    [Test]
    public async Task Tls13ShouldVerifyBothPeerIdentitiesBeforeServingRpc()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348))
            return;

        using var certificates = new Tls13TestCertificates();
        await using var server = await StartServerAsync(0, certificates.ServerOptions(mutual: true));
        await using var client = CreateClient(server.Port, certificates.ClientOptions(certificates.Client));
        await client.ConnectAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        var service = await client.PrepareTestServiceAsync<ITlsIntegrationService>();
        await VerifyRpcShapesAsync(service).WaitAsync(TimeSpan.FromSeconds(10));
        var selector = ((SharpLinkClient)client).GetVersionConnections().Single();
        Ensure(selector.TryGetConnection(out var connection) &&
            connection.Session.CaptureSupportSnapshot().TlsProtocol == nameof(SslProtocols.Tls13),
            "expected an active TLS 1.3 session");

        var wrongHost = certificates.ClientOptions(certificates.Client);
        wrongHost.TargetHost = "wrong.example";
        await AssertRejectedAsync(wrongHost, "wrong server identity");
        using var unrelated = new Tls13TestCertificates();
        await AssertRejectedAsync(unrelated.ClientOptions(certificates.Client), "untrusted server CA");
        await AssertRejectedAsync(certificates.ClientOptions(null), "missing client certificate");
        using var other = certificates.IssueOtherClient();
        await AssertRejectedAsync(certificates.ClientOptions(other), "wrong client from the same CA");
        Ensure(await service.AddAsync(19, 23).AsTask().WaitAsync(TimeSpan.FromSeconds(5)) == 42,
            "the authenticated connection must stay healthy");

        async Task AssertRejectedAsync(SslClientAuthenticationOptions options, string name)
        {
            await using var rejected = CreateClient(server.Port, options);
            await EnsureTlsFailure(() => rejected.ConnectAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)), name);
        }
    }

    [Test]
    [NotInParallel]
    public async Task RuntimeMultiClusterAddAndReplaceShouldPreserveTlsAndAuthenticationConfiguration()
    {
        using var certificate = CreateCertificate("localhost", serverAuthentication: true);
        await using var firstServer = await StartServerAsync(
            0,
            CreateServerOptions(certificate),
            expectedAuthenticationToken: "runtime-token");
        await using var secondServer = await StartServerAsync(
            0,
            CreateServerOptions(certificate),
            expectedAuthenticationToken: "runtime-token");
        await using var client = SharpLinkMultiClusterClientBuilder.Create().DisableRequestTimeout()
            .AddCluster(
                "bootstrap",
                child => child
                    .UseTcp(
                        IPAddress.Loopback.ToString(),
                        firstServer.Port,
                        CreateClientOptions("localhost"),
                        TimeSpan.FromSeconds(2))
                    .UseAuthenticator(CreateClientAuthenticator("runtime-token")),
                slot => slot.AllowDynamicContracts = true)
            .Build();
        await client.StartAsync();
        await client.WaitForReadyAsync("bootstrap").AsTask().WaitAsync(TimeSpan.FromSeconds(4));

        await client.AddClusterAsync(
            "runtime",
            child => child
                .UseTcp(
                    IPAddress.Loopback.ToString(),
                    firstServer.Port,
                    CreateClientOptions("localhost"),
                    TimeSpan.FromSeconds(2))
                .UseAuthenticator(CreateClientAuthenticator("runtime-token")));
        await client.WaitForReadyAsync("runtime").AsTask().WaitAsync(TimeSpan.FromSeconds(4));
        var original = client.CreateProxy<ITlsIntegrationService>();
        await original.PrepareAsync(TimeSpan.FromSeconds(4));
        Ensure(await original.Service.AddAsync(20, 22) == 42,
            "runtime Add must preserve TLS and client authentication configuration");

        await client.ReplaceClusterAsync(
            "runtime",
            child => child
                .UseTcp(
                    IPAddress.Loopback.ToString(),
                    secondServer.Port,
                    CreateClientOptions("localhost"),
                    TimeSpan.FromSeconds(2))
                .UseAuthenticator(CreateClientAuthenticator("runtime-token")),
            TimeSpan.FromSeconds(2));
        var replacement = client.CreateProxy<ITlsIntegrationService>();
        await replacement.PrepareAsync(TimeSpan.FromSeconds(4));
        Ensure(await replacement.Service.AddAsync(19, 23) == 42,
            "runtime Replace must preserve TLS and client authentication configuration");
    }

    [Test]
    public async Task TlsShouldProtectAllRpcShapesAndReconnect()
    {
        using var certificate = CreateCertificate("localhost", serverAuthentication: true);
        var port = GetFreePort();
        await using var firstServer = await StartServerAsync(port, CreateServerOptions(certificate));
        await using var client = CreateClient(port, CreateClientOptions("localhost"));
        var proxy = client.CreateProxy<ITlsIntegrationService>();
        await client.ConnectAsync();
        var original = firstServer.CaptureGrant(client.GetVersionConnections().Single());
        await proxy.PrepareAsync(TimeSpan.FromSeconds(4));
        await VerifyRpcShapesAsync(proxy.Service);
        original.AssertReused();

        await firstServer.StopAsync();
        var concreteClient = (SharpLinkClient)client;
        await WaitUntilAsync(() => concreteClient.ReadyConnectionCount == 0);
        await using var secondServer = await StartServerAsync(port, CreateServerOptions(certificate));
        await WaitUntilAsync(() =>
            concreteClient.ReadyConnectionCount != 0 &&
            concreteClient.ClusterState == SharpLinkClusterState.Ready);
        var replacement = secondServer.CaptureGrant(client.GetVersionConnections().Single());
        Ensure(!original.Session.IsConnected, "the previous TLS session is closed");
        replacement.AssertIsolatedFrom(original);
        Ensure(await proxy.Service.AddAsync(20, 22).AsTask().WaitAsync(TimeSpan.FromSeconds(4)) == 42 &&
               replacement.Peer.LastAcceptedRequestId > 0, "the existing proxy dispatches on the new TLS session");
        replacement.AssertReused();
        await proxy.PrepareAsync(TimeSpan.FromSeconds(4));
        replacement.AssertReused();
    }

    [Test]
    public async Task TlsShouldRejectWrongHostname()
    {
        using var certificate = CreateCertificate("localhost", serverAuthentication: true);
        await using var server = await StartServerAsync(0, CreateServerOptions(certificate));
        await using var client = CreateClient(server.Port, CreateClientOptions("wrong.example"));
        await EnsureThrows<AuthenticationException>(client.ConnectAsync().AsTask(), "wrong TLS hostname");
    }

    [Test]
    public async Task TlsShouldRejectUntrustedCertificateByDefault()
    {
        using var certificate = CreateCertificate("localhost", serverAuthentication: true);
        await using var server = await StartServerAsync(0, CreateServerOptions(certificate));
        await using var client = CreateClient(server.Port, new SslClientAuthenticationOptions
        {
            TargetHost = "localhost"
        });
        await EnsureThrows<AuthenticationException>(client.ConnectAsync().AsTask(), "untrusted TLS certificate");
    }

    [Test]
    public async Task TlsShouldRejectExpiredCertificate()
    {
        using var certificate = CreateCertificate(
            "localhost",
            serverAuthentication: true,
            notBefore: DateTimeOffset.UtcNow.AddDays(-3),
            notAfter: DateTimeOffset.UtcNow.AddDays(-2));
        await using var server = await StartServerAsync(0, CreateServerOptions(certificate));
        await using var client = CreateClient(server.Port, CreateClientOptions("localhost"));
        await EnsureThrows<AuthenticationException>(client.ConnectAsync().AsTask(), "expired TLS certificate");
    }

    [Test]
    public async Task MutualTlsShouldRejectMissingOrUnexpectedAndAcceptExpectedClientCertificate()
    {
        using var serverCertificate = CreateCertificate("localhost", serverAuthentication: true);
        using var clientCertificate = CreateCertificate("sharplink-client", serverAuthentication: false);
        var serverOptions = CreateServerOptions(serverCertificate);
        serverOptions.ClientCertificateRequired = true;
        serverOptions.EnabledSslProtocols = SslProtocols.Tls12;
        serverOptions.RemoteCertificateValidationCallback = (_, certificate, _, _) =>
            ValidateExpectedCertificate(certificate, clientCertificate);
        await using var server = await StartServerAsync(0, serverOptions);

        var missingCertificateOptions = CreateClientOptions("localhost");
        missingCertificateOptions.EnabledSslProtocols = SslProtocols.Tls12;
        missingCertificateOptions.ClientCertificates = new X509CertificateCollection();
        missingCertificateOptions.LocalCertificateSelectionCallback = static (_, _, _, _, _) => null;
        await using (var missingCertificateClient = CreateClient(server.Port, missingCertificateOptions))
        {
            await EnsureTlsFailure(() => missingCertificateClient.ConnectAsync().AsTask(),
                "missing mutual TLS certificate must fail before RPC preparation");
        }

        var clientOptions = CreateClientOptions("localhost");
        clientOptions.EnabledSslProtocols = SslProtocols.Tls12;
        clientOptions.ClientCertificates = new X509CertificateCollection { clientCertificate };
        await using var client = CreateClient(server.Port, clientOptions);
        await client.ConnectAsync();
        var service = await client.PrepareTestServiceAsync<ITlsIntegrationService>();
        Ensure(await service.AddAsync(2, 3) == 5, "mutual TLS RPC");
    }

    [Test]
    public void CertificateValidationShouldRejectMissingCertificateRegardlessOfPlatformErrors()
    {
        using var chain = new X509Chain();
        Ensure(!ValidateTestCertificate(this, null, null, SslPolicyErrors.None),
            "missing certificate without a chain");
        Ensure(!ValidateTestCertificate(this, null, chain, SslPolicyErrors.None),
            "missing certificate with a chain");
        Ensure(!ValidateTestCertificate(
                this,
                null,
                null,
                SslPolicyErrors.RemoteCertificateNotAvailable),
            "missing certificate policy error");
    }

    [Test]
    public async Task MutualTlsShouldPreserveClientCertificateContext()
    {
        using var serverCertificate = CreateCertificate("localhost", serverAuthentication: true);
        using var clientCertificate = CreateCertificate("sharplink-client", serverAuthentication: false);
        var serverOptions = CreateServerOptions(serverCertificate);
        serverOptions.ClientCertificateRequired = true;
        serverOptions.EnabledSslProtocols = SslProtocols.Tls12;
        serverOptions.RemoteCertificateValidationCallback = (_, certificate, _, _) =>
            ValidateExpectedCertificate(certificate, clientCertificate);
        await using var server = await StartServerAsync(0, serverOptions);

        var clientOptions = CreateClientOptions("localhost");
        clientOptions.EnabledSslProtocols = SslProtocols.Tls12;
        clientOptions.ClientCertificateContext = SslStreamCertificateContext.Create(
            clientCertificate,
            additionalCertificates: null,
            offline: true);
        await using var client = CreateClient(server.Port, clientOptions);
        await client.ConnectAsync();
        var proxy = client.CreateProxy<ITlsIntegrationService>();
        await proxy.PrepareAsync(TimeSpan.FromSeconds(4));
        Ensure(await proxy.Service.AddAsync(3, 4) == 7,
            "client certificate context mutual TLS RPC");
    }

    [Test]
    public async Task TlsHandshakeShouldHonorIndependentTimeout()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var acceptCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var acceptTask = listener.AcceptSocketAsync(acceptCts.Token).AsTask();
        await using var client = SharpLinkClientBuilder.Create().DisableRequestTimeout()
            .UseTcp(
                IPAddress.Loopback.ToString(),
                port,
                new SslClientAuthenticationOptions { TargetHost = "localhost" },
                TimeSpan.FromMilliseconds(100))
            .Build();

        try
        {
            var exception = await EnsureThrows<SharpLinkException>(
                client.ConnectAsync().AsTask(),
                "TLS handshake timeout");
            Ensure(exception.Code == SharpLinkErrorCode.Unavailable, "TLS timeout error code");
        }
        finally
        {
            listener.Stop();
            if (acceptTask.IsCompletedSuccessfully)
                acceptTask.Result.Dispose();
        }
    }

    [Test]
    public async Task StaticTlsEndpointsShouldUseEndpointAuthorityAndIsolateFailure()
    {
        using var certificate = CreateCertificate("localhost", serverAuthentication: true);
        await using var first = await StartServerAsync(0, CreateServerOptions(certificate));
        await using var second = await StartServerAsync(0, CreateServerOptions(certificate));
        var tlsOptions = CreateClientOptions(string.Empty);
        await using var client = SharpLinkClientBuilder.Create().DisableRequestTimeout()
            .UseHeartbeat(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(2))
            .UseEndpoints(
                [
                    new SharpLinkEndpoint
                    {
                        Id = "first",
                        Address = new SharpLinkTcpAddress(IPAddress.Loopback.ToString(), first.Port),
                        Authority = "localhost"
                    },
                    new SharpLinkEndpoint
                    {
                        Id = "second",
                        Address = new SharpLinkTcpAddress(IPAddress.Loopback.ToString(), second.Port),
                        Authority = "localhost"
                    }
                ],
                SharpLinkTransportFactories.Sockets(tlsOptions, tlsHandshakeTimeout: TimeSpan.FromSeconds(2)))
            .UseLoadBalancing(SharpLinkLoadBalancingStrategy.RoundRobin)
            .Build();

        await client.ConnectAsync();
        await WaitUntilAsync(() => ((SharpLinkClient)client).ReadyConnectionCount == 2);
        var ready = client.GetVersionConnections();
        var firstGrant = first.CaptureGrant(ready.Single(selector => selector.EndpointId == "first"));
        var secondGrant = second.CaptureGrant(ready.Single(selector => selector.EndpointId == "second"));
        firstGrant.AssertIsolatedFrom(secondGrant);
        var proxy = client.CreateProxy<ITlsIntegrationService>(new RpcProxyOptions { BalancePreparedEndpoints = true });
        await proxy.PrepareAsync(TimeSpan.FromSeconds(5));
        firstGrant.AssertIdle();
        secondGrant.AssertIdle();
        Ensure(await proxy.Service.AddAsync(5, 6) == 11 && await proxy.Service.AddAsync(8, 9) == 17 &&
               firstGrant.Peer.LastAcceptedRequestId > 0 && secondGrant.Peer.LastAcceptedRequestId > 0,
            "both static TLS sessions serve RPCs through their own grants");
        firstGrant.AssertReused();
        secondGrant.AssertReused();
        var previousRequest = secondGrant.Peer.LastAcceptedRequestId;
        await first.StopAsync();
        await WaitUntilAsync(() => ((SharpLinkClient)client).ReadyConnectionCount == 1);
        Ensure(await proxy.Service.AddAsync(7, 8) == 15 && secondGrant.Peer.LastAcceptedRequestId > previousRequest,
            "the surviving TLS session serves the next call");
        secondGrant.AssertReused();
    }

    private static ISharpLinkClient CreateClient(int port, SslClientAuthenticationOptions options)
        => SharpLinkClientBuilder.Create().DisableRequestTimeout()
            .UseTcp(IPAddress.Loopback.ToString(), port, options, TimeSpan.FromSeconds(2))
            .UseHeartbeat(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(2))
            .Build();

    private static async Task<TlsServerHarness> StartServerAsync(
        int port,
        SslServerAuthenticationOptions options,
        string? expectedAuthenticationToken = null)
    {
        var builder = SharpLinkServerBuilder.Create()
            .UseTcp(port, options, IPAddress.Loopback, tlsHandshakeTimeout: TimeSpan.FromSeconds(2))
            .UseHeartbeat(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(2));
        if (expectedAuthenticationToken is not null)
        {
            builder
                .UseAuthenticator(SharpLinkAuthenticator.CreateServer((request, _) => ValueTask.FromResult(
                    System.Text.Encoding.UTF8.GetString(request.Payload.Span) == expectedAuthenticationToken
                        ? SharpLinkAuthenticationResult.Success
                        : SharpLinkAuthenticationResult.Reject())))
                .RequireAuthentication();
        }
        var boundPort = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        var server = builder.Build();
        var cts = new CancellationTokenSource();
        var runTask = server.RunUntilStoppedAsync(cts.Token).AsTask();
        await Task.Yield();
        return new TlsServerHarness(boundPort, server, cts, runTask);
    }

    private static SslClientAuthenticationOptions CreateClientOptions(string targetHost)
        => new()
        {
            TargetHost = targetHost,
            RemoteCertificateValidationCallback = ValidateTestCertificate
        };

    private static ISharpLinkClientAuthenticator CreateClientAuthenticator(string token)
    {
        var payload = System.Text.Encoding.UTF8.GetBytes(token);
        return SharpLinkAuthenticator.CreateClient(
            _ => ValueTask.FromResult<ReadOnlyMemory<byte>>(payload));
    }

    private static SslServerAuthenticationOptions CreateServerOptions(X509Certificate2 certificate)
        => new()
        {
            ServerCertificate = certificate
        };

    private static bool ValidateTestCertificate(
        object sender,
        X509Certificate? certificate,
        X509Chain? chain,
        SslPolicyErrors errors)
    {
        if (certificate is null)
            return false;
        if ((errors & SslPolicyErrors.RemoteCertificateNameMismatch) != 0 ||
            (errors & SslPolicyErrors.RemoteCertificateNotAvailable) != 0)
        {
            return false;
        }

        if (chain is null)
            return errors == SslPolicyErrors.None;
        foreach (var status in chain.ChainStatus)
        {
            if (status.Status is X509ChainStatusFlags.UntrustedRoot or X509ChainStatusFlags.PartialChain)
                continue;
            if (status.Status != X509ChainStatusFlags.NoError)
                return false;
        }
        return true;
    }

    private static bool ValidateExpectedCertificate(
        X509Certificate? certificate,
        X509Certificate2 expected)
    {
        if (certificate is null)
            return false;

        return CryptographicOperations.FixedTimeEquals(
            certificate.GetCertHash(HashAlgorithmName.SHA256),
            expected.GetCertHash(HashAlgorithmName.SHA256));
    }

    private static X509Certificate2 CreateCertificate(
        string subjectName,
        bool serverAuthentication,
        DateTimeOffset? notBefore = null,
        DateTimeOffset? notAfter = null)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(
            $"CN={subjectName}",
            key,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment,
            true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection
            {
                new(serverAuthentication ? "1.3.6.1.5.5.7.3.1" : "1.3.6.1.5.5.7.3.2")
            },
            true));
        if (serverAuthentication)
        {
            var names = new SubjectAlternativeNameBuilder();
            names.AddDnsName(subjectName);
            request.CertificateExtensions.Add(names.Build());
        }

        using var generated = request.CreateSelfSigned(
            notBefore ?? DateTimeOffset.UtcNow.AddMinutes(-5),
            notAfter ?? DateTimeOffset.UtcNow.AddDays(2));
        return X509CertificateLoader.LoadPkcs12(
            generated.Export(X509ContentType.Pkcs12),
            password: null,
            X509KeyStorageFlags.DefaultKeySet);
    }

    private static async Task VerifyRpcShapesAsync(ITlsIntegrationService service)
    {
        Ensure(await service.AddAsync(1, 2) == 3, "TLS unary");
        Ensure(await service.SumAsync(ToAsync([1, 2, 3])) == 6, "TLS client stream");
        Ensure((await CollectAsync(service.RangeAsync(3))).SequenceEqual([0, 1, 2]), "TLS server stream");
        Ensure((await CollectAsync(service.EchoAsync(0L, ToAsync([4, 5])))).SequenceEqual([4, 5]), "TLS duplex stream");
    }

    private static async IAsyncEnumerable<int> ToAsync(IEnumerable<int> values)
    {
        foreach (var value in values)
        {
            yield return value;
            await Task.Yield();
        }
    }

    private static async Task<List<int>> CollectAsync(IAsyncEnumerable<int> values)
    {
        var result = new List<int>();
        await foreach (var value in values)
            result.Add(value);
        return result;
    }

    private static int GetFreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition())
            await Task.Delay(20, timeout.Token);
    }

    private static async Task<TException> EnsureThrows<TException>(Task task, string name)
        where TException : Exception
    {
        try
        {
            await task;
            throw new Exception($"assert failed: {name} should throw {typeof(TException).Name}");
        }
        catch (TException exception)
        {
            return exception;
        }
    }

    private static async Task EnsureTlsFailure(Func<Task> action, string name)
    {
        try
        {
            await action();
            throw new Exception($"assert failed: {name} should fail TLS authentication");
        }
        catch (Exception exception) when (exception is AuthenticationException or IOException or SharpLinkException)
        {
        }
    }

    private static void Ensure(bool condition, string name)
    {
        if (!condition)
            throw new Exception($"assert failed: {name}");
    }

    private sealed record TlsGrant(RpcSession Session, ServerConnectionState Peer, PreparedContractRoute Route, ulong Binds)
    {
        public void AssertIdle()
        {
            Ensure(Peer.PreparedBindings.Snapshot(Route.Acknowledgement.Contract) == (1, 0, 0) &&
                   Peer.PreparedBindings.Snapshot() is { Retiring: 0, Users: 0 } &&
                   Peer.LastAcceptedRequestId == 0, "one idle TLS contract grant before any RPC");
        }

        public void AssertIsolatedFrom(TlsGrant other)
        {
            Ensure(Peer.VersionSessionIdentity != other.Peer.VersionSessionIdentity &&
                   !ReferenceEquals(Session, other.Session) &&
                   !Route.IsOpenOn(other.Session) && !other.Route.IsOpenOn(Session),
                "TLS grants cannot authorize dispatch on another physical session");
        }

        public void AssertReused()
        {
            var receipt = Route.Acknowledgement;
            Ensure(Session.ContractBindOperationForDiagnostics == Binds &&
                   ReferenceEquals(Session.CapturePreparedRoute(receipt.Contract), Route) &&
                   Route.IsOpenOn(Session) && Peer.PreparedBindings.Snapshot(receipt.Contract).Open == 1 &&
                   Peer.PreparedBindings.TryResolve(receipt.BindingId, out var service) &&
                   service.GenerationContractId == receipt.Contract,
                "preparation and dispatch reuse the same TLS grant without another Bind");
        }
    }

    private sealed class TlsServerHarness(
        int port,
        ISharpLinkServer server,
        CancellationTokenSource cancellation,
        Task runTask) : IAsyncDisposable
    {
        private int _stopped;
        public int Port { get; } = port;

        public TlsGrant CaptureGrant(SharpLinkVersionConnection selector)
        {
            Ensure(selector.TryGetConnection(out var connection), "ready TLS endpoint");
            var session = connection.Session;
            var peer = ServerRegistryTestAccessor.ActiveConnections((SharpLinkServer)server).Values.Single();
            var local = session.CaptureSupportSnapshot();
            var remote = peer.Session.CaptureSupportSnapshot();
            Ensure(local.Tls && remote.Tls && local.TlsProtocol is not null && local.TlsProtocol == remote.TlsProtocol,
                "the client and server negotiated TLS on this connection");

            var contract = typeof(ITlsIntegrationService);
            Ensure(SharpLinkAssemblyManifestLoader.TryLoad(contract.Assembly, out var manifest).Succeeded,
                "generated TLS service manifest");
            var descriptor = manifest!.Contracts.Single(entry => entry.ContractType == contract);
            Ensure(session.TryCaptureHandshakeRoute(descriptor.ContractId, manifest.RpcAssemblyHash, out var route) &&
                   route.Acknowledgement.Authority.PhysicalSession == peer.VersionSessionIdentity &&
                   route.Acknowledgement.Routes?.Length == descriptor.Methods.Count,
                "all TLS methods are bound on this exact endpoint before proxy preparation");
            var grant = new TlsGrant(session, peer, route, session.ContractBindOperationForDiagnostics);
            grant.AssertIdle();
            return grant;
        }

        public async Task StopAsync()
        {
            if (Interlocked.Exchange(ref _stopped, 1) != 0)
                return;
            await server.StopAsync(TimeSpan.Zero);
            await cancellation.CancelAsync();
            await Task.WhenAny(runTask, Task.Delay(1000, CancellationToken.None));
        }

        public async ValueTask DisposeAsync()
        {
            await StopAsync();
            cancellation.Dispose();
        }
    }
}

[RpcContract]
public interface ITlsIntegrationService : IService
{
    [NonCancellable]
    ValueTask<int> AddAsync(int left, int right);
    [NonCancellable]
    ValueTask<int> SumAsync(IAsyncEnumerable<int> values);
    [NonCancellable]
    IAsyncEnumerable<int> RangeAsync(int count);
    [NonCancellable]
    IAsyncEnumerable<int> EchoAsync(long marker, IAsyncEnumerable<int> values);
}

[RpcService]
public sealed class TlsIntegrationService : ITlsIntegrationService
{
    public ValueTask<int> AddAsync(int left, int right) => ValueTask.FromResult(left + right);

    public async ValueTask<int> SumAsync(IAsyncEnumerable<int> values)
    {
        var sum = 0;
        await foreach (var value in values)
            sum += value;
        return sum;
    }

    public async IAsyncEnumerable<int> RangeAsync(int count)
    {
        for (var value = 0; value < count; value++)
        {
            yield return value;
            await Task.Yield();
        }
    }

    public async IAsyncEnumerable<int> EchoAsync(long marker, IAsyncEnumerable<int> values)
    {
        await foreach (var value in values)
            yield return value;
    }
}
