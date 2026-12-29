using System.Security.Authentication;
using static SharpLink.Testing.BindingCapacityFixture;

namespace SharpLink.IntegrationTests;

public partial class IntegrationBehaviorTests
{
    [Test]
    [Arguments(false, 1, 4096, 121, 16)]
    [Arguments(true, 1, 4096, 121, 16)]
    [Arguments(false, 16, 4096, 5, 1)]
    [Arguments(true, 16, 4096, 5, 1)]
    [Arguments(false, 64, 4096, 0, 0)]
    [Arguments(true, 64, 4096, 0, 0)]
    [Arguments(false, 64, 4, 98, 13)]
    [Arguments(true, 64, 4, 98, 13)]
    public async Task TcpAndTlsShouldBindEveryRequiredContractBeforeFirstGeneratedCall(
        bool tls, int knownPeerKiB, int clientFrameKiB, int expectedBinds, int expectedRounds)
    {
        // Successful replies reserve 89 bytes plus 132 per single-method grant.
        // A 4 KiB local limit still fits the full 3084-byte service manifest.
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = guard.Token;
        const int count = 128;
        var type = typeof(ITerminalObserverDrainProbe);
        var loaded = SharpLinkAssemblyManifestLoader.TryLoad(type.Assembly, out var generated);
        Ensure(loaded.Succeeded, "load the generated unary proxy and service");
        var last = generated!.Contracts.Single(c => c.ContractType == type);
        var service = generated!.Services.Single(s => s.ContractType == type);
        var manifest = new BindingManifest(count, last: (last, service));
        var source = new FixedGeneratedManifestSource([manifest]);
        var host = SharpLinkServerBuilder.Create().UseGeneratedManifestSource(source);
        var dialer = SharpLinkClientBuilder.Create().UseGeneratedManifestSource(source).UseRequestTimeout();
        if (knownPeerKiB != 1)
            dialer.UseProtocol(o => o.KnownPeerHandshakeFramePayloadBytes = knownPeerKiB * 1024);
        if (clientFrameKiB != 4096)
            dialer.UseProtocol(o => o.MaxFramePayloadBytes = clientFrameKiB * 1024);
        var require = typeof(SharpLinkClientBuilder).GetMethod(nameof(SharpLinkClientBuilder.RequireContract))!;
        foreach (var contract in manifest.Contracts)
            require.MakeGenericMethod(contract.ContractType).Invoke(dialer, null);

        using var certificates = tls ? new Tls13TestCertificates() : null;
        var forceTls13 = OperatingSystem.IsLinux() || OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348);
        var serverOptions = certificates?.ServerOptions(mutual: false);
        var clientOptions = certificates?.ClientOptions(null);
        if (serverOptions is null)
            host.UseTcp(0, IPAddress.Loopback);
        else
        {
            // Other platforms still authenticate localhost against the test CA
            // and run the same protocol assertions with OS-selected TLS.
            if (!forceTls13)
                serverOptions.EnabledSslProtocols = clientOptions!.EnabledSslProtocols = SslProtocols.None;
            host.UseTcp(0, serverOptions, IPAddress.Loopback);
        }
        var port = ((IPEndPoint)host.Transport!.LocalEndPoint!).Port;
        if (clientOptions is null)
            dialer.UseTcp("127.0.0.1", port);
        else
            dialer.UseTcp("127.0.0.1", port, clientOptions);

        await using var server = (SharpLinkServer)host.Build();
        var registry = ReadCreditTestField<ServerConnectionRegistry>(server, "_connectionRegistry");
        var clock = new BootstrapRoundClock();
        await using var client = (SharpLinkClient)dialer.UseTimeProvider(clock).Build();
        await server.StartAsync(ct);
        clock.Registry = registry;
        await client.ConnectAsync(ct);
        clock.Registry = null;

        var local = ReadCreditTestField<ClientConnection[]>(client, "_readyConnections").Single().Session;
        var peer = registry.SnapshotActive().Single();
        var table = peer.PreparedBindings;
        var clientState = local.CaptureSupportSnapshot();
        var serverState = peer.Session.CaptureSupportSnapshot();
        Ensure(clientState.Tls == tls && serverState.Tls == tls &&
               (!tls || (clientState.TlsProtocol is nameof(SslProtocols.Tls12) or nameof(SslProtocols.Tls13)) &&
                clientState.TlsProtocol == serverState.TlsProtocol &&
                (!forceTls13 || clientState.TlsProtocol == nameof(SslProtocols.Tls13))),
            "both endpoints must agree on transport protection, including TLS 1.3 where required");
        Ensure(clientState.MaxFramePayloadBytes == clientFrameKiB * 1024 &&
               clientState.MaxFramePayloadBytes == serverState.MaxFramePayloadBytes &&
               clientState.Capabilities == serverState.Capabilities &&
               (local.NegotiatedCapabilities & ProtocolV2Capabilities.BootstrapBindWindow) != 0,
            "the bootstrap hint must not change the negotiated frame limit or disable windows");
        Ensure(local.PreparedBindingCount == count && table.Snapshot() == (count, 0, 0),
            "all 128 grants are live at both endpoints before the first call");
        Ensure(clock.Starts.Count == expectedRounds, "one binding budget per window or serial tail");
        for (var i = 0; i < clock.Starts.Count; i++)
        {
            var (operation, open) = clock.Starts[i];
            Ensure(operation == (ulong)(8 * i) && open == count - expectedBinds + 8 * i,
                "each next window starts with the handshake prefix and all previous receipts");
        }
        CheckOperations();
        foreach (var contract in manifest.Contracts)
        {
            var methodId = contract.Methods.Single().MethodId;
            Ensure(local.TryCaptureHandshakeRoute(contract.ContractId, manifest.RpcAssemblyHash, out var grant),
                "every required declaration owns a route on this session");
            var target = table.BorrowDispatch(grant.GetRouteId(methodId), out var use);
            using (use)
                Ensure(target.HasMethod && target.Facts.Descriptor.ContractId == contract.ContractId &&
                       target.Facts.Descriptor.MethodId == methodId, "the listener resolves the exact method");
        }

        var terminal = local.CapturePreparedRoute(last.ContractId);
        Ensure(await client.GetProxy<ITerminalObserverDrainProbe>().EchoAsync(41).AsTask().WaitAsync(ct) == 42,
            "the last declaration dispatches through its generated proxy and executor");
        Ensure(ReferenceEquals(terminal, local.CapturePreparedRoute(last.ContractId)) &&
               local.PreparedBindingCount == count && table.Snapshot().Open == count,
            "the first call retains the original grant");
        CheckOperations();

        void CheckOperations()
        {
            Ensure(local.ContractBindOperationForDiagnostics == (ulong)expectedBinds &&
                   ReadCreditTestField<ulong>(table, "_operation") == (ulong)expectedBinds,
                "only the overflow declarations issue standalone Bind operations");
        }
    }

    // The isolated client creates one Bind budget just before each window or
    // standalone Bind. The previous window must already have been acknowledged.
    // Leave real deadlines running and observe protocol state, never elapsed time.
    private sealed class BootstrapRoundClock : TimeProvider
    {
        internal ServerConnectionRegistry? Registry { get; set; }
        internal List<(ulong Operation, int Open)> Starts { get; } = [];

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (Registry is { } registry && dueTime == RpcSession.ContractBindingTimeout &&
                period == Timeout.InfiniteTimeSpan)
            {
                var table = registry.SnapshotActive().Single().PreparedBindings;
                Starts.Add((ReadCreditTestField<ulong>(table, "_operation"), table.Snapshot().Open));
            }
            return base.CreateTimer(callback, state, dueTime, period);
        }
    }
}
