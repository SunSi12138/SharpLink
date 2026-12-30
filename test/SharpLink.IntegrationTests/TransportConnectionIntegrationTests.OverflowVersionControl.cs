using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public partial class TransportConnectionIntegrationTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public Task AuthenticatedPeerCanQueryInventoryWhileOverflowBindAckIsPending(bool offerFirst)
        => ExerciseBootstrapControlAsync(offerFirst, beforeManifest: false);

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public Task ClientAcceptsLegacyVersionControlBeforeTheBootstrapManifest(bool offerFirst)
        => ExerciseBootstrapControlAsync(offerFirst, beforeManifest: true);

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public Task BootstrapInventoryRejectsAnAuthorityDifferentFromTheOffer(bool beforeManifest)
        => ExerciseBootstrapControlAsync(offerFirst: true, beforeManifest, wrongSession: true);

    private static async Task ExerciseBootstrapControlAsync(bool offerFirst, bool beforeManifest, bool wrongSession = false)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var clock = new ManualTimeProvider();
        var listener = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .DisableAutomaticServiceRegistration().EnableService<IConnectionBehaviorService>()
            .UseAuthenticator(CreateServerAuthenticator(token => token == "peer"
                ? SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("peer"))
                : SharpLinkAuthenticationResult.Reject())).RequireAuthentication();
        var port = ((IPEndPoint)listener.Transport!.LocalEndPoint!).Port;
        await using var server = (SharpLinkServer)listener.Build();
        server.VersionCoordinationMode = VersionCoordinationPolicy.Manual;
        await server.StartAsync(ct);

        // Delay Bind on a TCP relay to put server control requests ahead of
        // BindAck. To model the 4.0 race, hold the initial manifest instead.
        using var relay = new TcpListener(IPAddress.Loopback, 0);
        relay.Start();
        await using var client = (SharpLinkClient)SharpLinkClientBuilder.Create().UseRequestTimeout()
            .UseTcp("127.0.0.1", ((IPEndPoint)relay.LocalEndpoint).Port)
            .UseTimeProvider(clock).UseAuthenticator(CreateClientAuthenticator("peer"))
            .UseProtocol(options => options.MaxHandshakeBindEntries = 0)
            .RequireContract<IConnectionBehaviorService>().Build();
        client.VersionCoordinationMode = VersionCoordinationPolicy.Manual;
        var connect = client.ConnectAsync(ct).AsTask();
        using var downstream = await relay.AcceptTcpClientAsync(ct);
        using var upstream = new TcpClient();
        await upstream.ConnectAsync(IPAddress.Loopback, port, ct);
        var dialer = downstream.GetStream();
        var host = upstream.GetStream();
        await host.WriteAsync(await ReadAsync(dialer, ProtocolV2FrameType.HandshakeRequest), ct);
        await dialer.WriteAsync(await ReadAsync(host, ProtocolV2FrameType.HandshakeResponse), ct);
        var held = await ReadAsync(host, ProtocolV2FrameType.ContractManifest);
        byte[]? request = null;
        if (!beforeManifest)
        {
            await dialer.WriteAsync(held, ct);
            request = await ReadAsync(dialer, ContractBindingWire.Bind);
        }
        while (server.GetVersionPeers().Count == 0)
            await Task.Delay(1, ct);
        var peer = server.GetVersionPeers().Single();
        var (contract, registration) = ServerRegistryTestAccessor.Services(server).Single();
        var session = ServerRegistryTestAccessor.ActiveConnections(server).Values.Single().Session;
        var change = default(VersionCoordinationChange);
        if (offerFirst)
        {
            var original = registration.VersionTarget;
            change = new(session.NextVersionTransitionId(), WireVersionInitiator.Server,
                new(peer.ServerInstanceId, peer.ServerRegistryEpoch, peer.PhysicalSessionId), contract,
                registration.RegisteredContractFingerprint,
                original, new(Guid.NewGuid(), original.Publication + 1));
            await session.SendVersionCoordinationAsync(new(VersionCoordinationPhase.Offer, change), ct);
            await dialer.WriteAsync(await ReadAsync(host, ContractBindingWire.Coordination), ct);
        }

        var query = server.QueryPeerVersionInventoryAsync(peer, ct).AsTask();
        var queryFrame = await ReadAsync(host, ContractBindingWire.InventoryQuery);
        if (wrongSession)
            queryFrame[^1] ^= 1;
        await dialer.WriteAsync(queryFrame, ct);
        if (request is not null)
        {
            await host.WriteAsync(request, ct);
            held = await ReadAsync(host, ContractBindingWire.BindAck);
        }
        var toServer = dialer.CopyToAsync(host, ct);
        Task toClient = Task.CompletedTask;
        try
        {
            if (wrongSession)
            {
                await EnsureThrowsSharpLink(connect.WaitAsync(ct), "inconsistent session identity",
                    SharpLinkErrorCode.ProtocolViolation);
                Ensure(client.ReadyConnectionCount == 0, "a conflicting inventory request cannot publish Ready");
                return;
            }

            // With the enrollment clock frozen, awaiting the offer on the reader
            // would prevent this query from ever completing.
            var inventory = await query.WaitAsync(ct);
            Ensure(inventory.Session == peer && inventory.Registrations.Single(item => item.ContractId == contract) ==
                   client.GetLocalVersionInventory().Registrations.Single(item => item.ContractId == contract) &&
                   client.ReadyConnectionCount == 0 && !connect.IsCompleted,
                "the authenticated server can query the client before BindAck and client readiness");
            if (offerFirst)
            {
                clock.Advance(TimeSpan.FromMilliseconds(501));
                var decline = await session.ReadVersionCoordinationAsync(change, VersionCoordinationPhase.Declined, ct);
                Ensure(decline.DeclineReason == WireVersionDeclineReason.ApprovalRequired,
                    "an unenrolled manual peer declines while the binding is still outstanding");
            }

            await dialer.WriteAsync(held, ct);
            toClient = host.CopyToAsync(dialer, ct);
            await connect.WaitAsync(ct);
            var connection = client.GetVersionConnections().Single();
            Ensure(connection.TryGetConnection(out var ready) &&
                   await client.GetProxy<IConnectionBehaviorService>().PingAsync(41).AsTask().WaitAsync(ct) == 42 &&
                   ready.Session.ContractBindOperationForDiagnostics == 1 &&
                   (await server.QueryPeerVersionInventoryAsync(peer, ct)).Session == peer,
                "the normal reader resumes on the original session without a second Bind");
        }
        finally
        {
            await guard.CancelAsync();
            await Task.WhenAll(toServer, toClient, connect, query).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        async Task<byte[]> ReadAsync(NetworkStream source, ProtocolV2FrameType expected)
        {
            var header = new byte[ProtocolV3Constants.HeaderBytes];
            await source.ReadExactlyAsync(header, ct);
            var size = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));
            Ensure(header[0] == ProtocolV3Constants.Magic && header[1] == (byte)expected &&
                   size is >= 0 and <= SharpLinkProtocolOptions.DefaultMaxFramePayloadBytes, $"expected {expected}");
            var frame = new byte[header.Length + size];
            header.CopyTo(frame, 0);
            await source.ReadExactlyAsync(frame.AsMemory(header.Length), ct);
            return frame;
        }
    }
}
