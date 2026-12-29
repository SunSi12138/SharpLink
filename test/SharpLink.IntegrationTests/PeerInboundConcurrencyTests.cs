using System.Threading.Channels;

namespace SharpLink.IntegrationTests;

public sealed class PeerInboundConcurrencyTests
{
    [Test]
    [Arguments("same", 2, (int)SharpLinkErrorDetails.ResourceExhausted.AdmissionConcurrency)]
    [Arguments("tenant", 2, 0)]
    [Arguments("tenant", 1, (int)SharpLinkErrorDetails.ResourceExhausted.AdmissionPartitionCapacity)]
    [Arguments("subject", 2, 0)]
    [Arguments("blank", 2, 0)]
    [Arguments("anonymous", 2, 0)]
    public async Task ReversePoolUsesOnlyAuthenticatedIdentitiesAndReclaimsCapacity(
        string scenario, int maxActive, int rejection)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = guard.Token;
        var ready = Channel.CreateUnbounded<IPeerSession>();
        var listener = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .AddService<IPeerReentry>(new Endpoint())
            .OnPeerConnected(peer => { ready.Writer.TryWrite(peer); });
        if (scenario != "anonymous")
            listener.UsePeerAuthenticator(Credentials());
        var port = ((IPEndPoint)listener.Transport!.LocalEndPoint!).Port;
        await using var server = listener.Build();
        await server.StartAsync(ct);

        var endpoint = new Endpoint();
        var dialer = SharpLinkClientBuilder.Create().UseRequestTimeout().UseTcp("127.0.0.1", port)
            .UseConnectionPool(pool => { pool.MaxConnections = 2; pool.MinConnections = 2; })
            .UsePeerInboundConcurrency(1, maxActive)
            .AddService<IPeerReentry>(endpoint);
        if (scenario != "anonymous")
        {
            var handshakes = 0;
            dialer.UsePeerAuthenticator(SharpLinkAuthenticator.CreateServer((_, _) =>
            {
                var second = Interlocked.Increment(ref handshakes) == 2;
                var subject = scenario switch
                {
                    "blank" => " ",
                    "subject" when second => "Hub",
                    _ => "hub"
                };
                var tenant = scenario == "tenant" && second ? "North" : "north";
                return ValueTask.FromResult(SharpLinkAuthenticationResult.Authenticate(
                    new SharpLinkAuthenticationContext(subject, tenant)));
            }));
        }
        await using var client = dialer.Build();
        await client.ConnectAsync(ct);
        var first = (await ready.Reader.ReadAsync(ct)).GetProxy<IPeerReentry>();
        var second = (await ready.Reader.ReadAsync(ct)).GetProxy<IPeerReentry>();
        var held = first.BounceAsync(42, false, ct).AsTask();
        try
        {
            await endpoint.Started.Task.WaitAsync(ct);
            if (rejection == 0)
                await ExpectEchoAsync(second, ct);
            else
                await ExpectRejectionAsync(second, rejection, ct);
            await ExpectEchoAsync(client.GetProxy<IPeerReentry>(), ct);
        }
        finally { endpoint.Release.TrySetResult(); }
        if (await held.WaitAsync(ct) != 42)
            throw new InvalidOperationException("A held reverse call lost its response.");

        // The response can arrive before the server finishes returning its reservation.
        while (true)
        {
            try { await ExpectEchoAsync(second, ct); break; }
            catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.ResourceExhausted &&
                error.DetailCode is SharpLinkErrorDetails.ResourceExhausted.AdmissionConcurrency or
                    SharpLinkErrorDetails.ResourceExhausted.AdmissionPartitionCapacity)
            { await Task.Delay(1, ct); }
        }
    }

    [Test]
    public async Task FullBudgetsRejectNewReentryWhileBothRepliesComplete()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = guard.Token;
        var ready = Channel.CreateUnbounded<IPeerSession>();
        var hub = new Endpoint();
        var worker = new Endpoint();
        var listener = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .RequireAuthentication().UseAuthenticator(Identity("worker")).UsePeerAuthenticator(Credentials())
            .UsePeerInboundConcurrency(1, 1).AddService<IPeerReentry>(hub)
            .OnPeerConnected(peer => { ready.Writer.TryWrite(peer); });
        var port = ((IPEndPoint)listener.Transport!.LocalEndPoint!).Port;
        await using var server = listener.Build();
        await server.StartAsync(ct);

        ISharpLinkClient Dial() => SharpLinkClientBuilder.Create().UseRequestTimeout().UseTcp("127.0.0.1", port)
            .UseAuthenticator(Credentials()).UsePeerAuthenticator(Identity("hub"))
            .UsePeerInboundConcurrency(1, 1).AddService<IPeerReentry>(worker).Build();
        await using var first = Dial();
        await first.ConnectAsync(ct);
        hub.Next = (await ready.Reader.ReadAsync(ct)).GetProxy<IPeerReentry>();
        await using var sibling = Dial();
        await sibling.ConnectAsync(ct);
        await ready.Reader.ReadAsync(ct);
        worker.Next = sibling.GetProxy<IPeerReentry>();
        worker.Reenter = true;

        // The first handler holds the listener permit, the second holds the reverse permit.
        // A third hop via a different physical connection must fail immediately.
        if (await first.GetProxy<IPeerReentry>().BounceAsync(40, true, ct).AsTask().WaitAsync(ct) != 42)
            throw new InvalidOperationException("An exhausted inbound budget blocked an existing response.");
        while (((SharpLinkServer)server).ActiveCallCountForDiagnostics != 0)
            await Task.Delay(1, ct);
        await ExpectEchoAsync(worker.Next, ct);
    }

    private static ISharpLinkClientAuthenticator Credentials()
        => SharpLinkAuthenticator.CreateClient(_ => ValueTask.FromResult<ReadOnlyMemory<byte>>(new byte[] { 1 }));

    private static ISharpLinkServerAuthenticator Identity(string subject)
        => SharpLinkAuthenticator.CreateServer((_, _) => ValueTask.FromResult(
            SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext(subject, "north"))));

    private static async Task ExpectEchoAsync(IPeerReentry proxy, CancellationToken ct)
    {
        if (await proxy.EchoAsync(7, ct).AsTask().WaitAsync(ct) != 7)
            throw new InvalidOperationException("The peer returned the wrong response.");
    }

    private static async Task ExpectRejectionAsync(IPeerReentry proxy, int detail, CancellationToken ct)
    {
        try { await ExpectEchoAsync(proxy, ct); }
        catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.ResourceExhausted &&
            error.DetailCode == detail)
        { return; }
        throw new InvalidOperationException("An extra connection bypassed the shared inbound budget.");
    }

    private sealed class Endpoint : IPeerReentry
    {
        internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal IPeerReentry Next = null!;
        internal bool Reenter;

        public ValueTask<int> EchoAsync(int value, CancellationToken ct) => ValueTask.FromResult(value);

        public async ValueTask<int> BounceAsync(int value, bool saturate, CancellationToken ct)
        {
            if (!saturate)
            {
                Started.TrySetResult();
                await Release.Task.WaitAsync(ct);
                return value;
            }
            if (!Reenter)
                return 1 + await Next.BounceAsync(value, true, ct);
            await ExpectRejectionAsync(Next, SharpLinkErrorDetails.ResourceExhausted.AdmissionConcurrency, ct);
            return value + 1;
        }

        public IAsyncEnumerable<byte[]> BlocksAsync(CancellationToken ct) => throw new NotSupportedException();
    }
}
