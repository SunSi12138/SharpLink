namespace SharpLink.IntegrationTests;

public sealed partial class GeneratedUnaryResultOwnerTests
{
    [Test]
    [NotInParallel]
    [Arguments(0, false)] // No summary or piggyback slots.
    [Arguments(1, false)] // One service omitted from the forward summary.
    [Arguments(2, false)] // Both callbacks fit.
    [Arguments(3, true)]  // The third contract has more methods than the whole budget.
    public async Task ReverseHandshakePrefersAdvertisedCallbacksWithinItsOwnBudget(int maximum, bool includeLarge)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var listener = new RecordingListener();
        var ready = new TaskCompletionSource<IPeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = SharpLinkServerBuilder.Create().UseTransport(listener)
            .UseProtocol(o => o.MaxHandshakeBindEntries = maximum)
            .RequireAuthentication()
            .UseAuthenticator(AuthenticatePeer("device"))
            .UsePeerAuthenticator(PeerCredential("hub"))
            .OnPeerConnected(peer => { ready.TrySetResult(peer); })
            .Build();
        await server.StartAsync(ct);

        var dialer = new RecordingDialer(listener.LocalEndPoint!);
        var callbacks = new SummaryCallbacks();
        var builder = SharpLinkClientBuilder.Create().UseTransport(dialer).UseRequestTimeout()
            .UseProtocol(o => o.MaxHandshakeBindEntries = maximum)
            .DisableImplicitContractBinding() // Reserve the physical offer for service summaries.
            .UseAuthenticator(PeerCredential("device"))
            .UsePeerAuthenticator(AuthenticatePeer("hub"))
            .AddService<IPeerDeadlineHub>(callbacks)
            .AddService<IPeerDeadlineRelay>(callbacks);
        if (includeLarge)
            builder.AddService<IJsonGateway>(new JsonGateway());
        await using var client = builder.Build();
        await client.ConnectAsync(ct);
        var peer = await ready.Task.WaitAsync(ct);
        Require(peer.PeerId == "device", "authenticated physical identity");
        var pair = await PeerFlowPair.CaptureAsync(client, peer, ct);
        var reverse = pair.Reverse.Client.Session;
        var before = reverse.ContractBindOperationForDiagnostics;
        Require(await peer.GetProxy<IPeerDeadlineHub>().ProbeAsync().AsTask().WaitAsync(ct) is [17],
            "callback authenticated independently");
        Require(await peer.GetProxy<IPeerDeadlineRelay>().RelayAsync().AsTask().WaitAsync(ct) is [25],
            "the other callback remains reachable even if omitted");
        if (includeLarge)
            Require(await peer.GetProxy<IJsonGateway>().AddAsync(17, 25).AsTask().WaitAsync(ct) == 42,
                "large declarations remain eligible for standalone binding");
        Require(before == reverse.ContractBindOperationForDiagnostics, "no new Bind on the first reverse calls");

        var hub = client.GetLocalContract<IPeerDeadlineHub>();
        var relay = client.GetLocalContract<IPeerDeadlineRelay>();
        var services = new HashSet<long> { hub.ContractId, relay.ContractId };
        if (includeLarge)
            services.Add(client.GetLocalContract<IJsonGateway>().ContractId);
        var limits = new SharpLinkProtocolOptions { MaxHandshakeBindEntries = maximum };
        var sent = dialer.Snapshot();
        var received = listener.Snapshot();
        ProtocolV2PayloadCodec.ReadHandshakeRequest(Frames(sent, ProtocolV2FrameType.HandshakeRequest).Single(),
            limits, out var physical);
        var hints = physical.Exposed.ToArray();
        Require(physical.Desired.IsEmpty && hints.Length == Math.Min(maximum, services.Count) &&
            hints.All(h => services.Contains(h.Contract) && h.Hash == hub.Hash), "actual dialer service summary");

        ProtocolV2PayloadCodec.ReadHandshakeRequest(Frames(received, Reverse(ProtocolV2FrameType.HandshakeRequest)).Single(),
            limits, out var offer);
        var expected = hints.Where(h => h.Contract == hub.ContractId || h.Contract == relay.ContractId).ToArray();
        var desired = offer.Desired.ToArray();
        var manifest = SharpLinkGeneratedAssemblyCatalog.CreateSnapshot()
            .Single(m => m.OwnerAssembly == typeof(IPeerDeadlineHub).Assembly);
        Require(desired.Length >= expected.Length, "missing advertised callbacks");
        foreach (var item in desired.Take(expected.Length))
        {
            Require(!item.Required && expected.Contains(item.Bind), "exact optional reverse declaration");
            var method = manifest.Contracts.Single(c => c.ContractId == item.Bind.Contract).Methods.Single();
            Require(item.Methods.Single() == new HandshakeMethod(method.MethodId, method.SignatureHash),
                "the reverse declaration uses the listener's generated method signature");
        }
        ProtocolV2PayloadCodec.ReadHandshakeResponse(Frames(sent, Reverse(ProtocolV2FrameType.HandshakeResponse)).Single(),
            limits, out var results);
        var granted = results.Where(r => r.Status == ContractBindStatus.Bound).Select(r => r.Contract).ToHashSet();
        Require(granted.SetEquals(expected.Select(h => h.Contract)), "only the reverse response grants the routes");

        // Overflow receipts are also marked FromHandshake. Count actual standalone Bind frames instead.
        var binds = Frames(received, Reverse(ContractBindingWire.Bind)).Select(p => ContractBindingWire.ReadBind(p)).ToArray();
        Require(binds.Length == services.Count - granted.Count &&
            services.Except(granted).ToHashSet().SetEquals(binds.Select(b => b.Contract)),
            "exactly one standalone Bind for each omitted or oversized callback");
    }

    private static ProtocolV2FrameType Reverse(ProtocolV2FrameType type) => (ProtocolV2FrameType)((byte)type ^ 0x40);

    private static List<ReadOnlySequence<byte>> Frames(byte[] snapshot, ProtocolV2FrameType type)
    {
        var buffer = new ReadOnlySequence<byte>(snapshot);
        var limits = new SharpLinkProtocolOptions();
        var result = new List<ReadOnlySequence<byte>>();
        while (ProtocolV3FrameParser.TryReadFrame(ref buffer, limits, out var header, out var payload))
            if (header.Type == type) result.Add(payload);
        return result;
    }

    private static ISharpLinkClientAuthenticator PeerCredential(string subject)
        => SharpLinkAuthenticator.CreateClient(_ =>
            ValueTask.FromResult<ReadOnlyMemory<byte>>(System.Text.Encoding.UTF8.GetBytes(subject)));

    private static ISharpLinkServerAuthenticator AuthenticatePeer(string subject)
        => SharpLinkAuthenticator.CreateServer((request, _) =>
            ValueTask.FromResult(request.Payload.Span.SequenceEqual(System.Text.Encoding.UTF8.GetBytes(subject))
                ? SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext(subject))
                : SharpLinkAuthenticationResult.Reject()));

    private sealed class SummaryCallbacks : IPeerDeadlineHub, IPeerDeadlineRelay
    {
        public ValueTask<long[]> ProbeAsync(SharpLinkCallContextValue call = default)
            => ValueTask.FromResult<long[]>([call.Authentication?.Subject == "hub" ? 17 : 0]);

        public ValueTask<long[]> RelayAsync() => ValueTask.FromResult<long[]>([25]);
    }
}
