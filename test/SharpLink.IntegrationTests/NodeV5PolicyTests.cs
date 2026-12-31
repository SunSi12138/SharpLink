using System.IO.Pipelines;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    public async Task CompressionNegotiationAppliesToEachSendingDirectionAndReleasesDecodeBudgets()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        using var runtime = new SharpLinkRuntimeContextBuilder()
            .Configure(options => options.Compression.Providers.Add(new TestCompressionProvider())).Build();
        var accepted = new TaskCompletionSource<PeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = SharpLinkNode.CreateBuilder().ListenTcp("tcp", IPAddress.Loopback, 0)
            .UseRuntimeContext(runtime).AllowAnonymous("tcp")
            .OnPeerConnected(peer => { accepted.TrySetResult(peer); return default; }).Build();
        await using var first = await server.CreateServiceAsync<ICompressionService>(new CompressionService(), Expose.On("tcp"), ct);
        await server.StartAsync(ct);
        var port = ((IPEndPoint)server.GetLocalEndPoint("tcp")!).Port;
        await using var client = SharpLinkNode.CreateBuilder().DialTcp("dial", "127.0.0.1", port)
            .UseRuntimeContext(runtime).AllowAnonymous("dial").Build();
        await using var second = await client.CreateServiceAsync<ICompressionService>(new CompressionService(), Expose.On("dial"), ct);
        await client.StartAsync(ct);
        var peer = await client.ConnectAsync("dial", ct);
        var reverse = await accepted.Task.WaitAsync(ct);
        Check(peer.CompressionProfile == "test.rle/v1" && reverse.CompressionProfile == peer.CompressionProfile,
            "Wire profile disagreement.");
        var payload = new byte[8192];
        Array.Fill(payload, (byte)43);
        var forward = peer.GetProxy<ICompressionService>();
        var small = new byte[3];
        Check((await forward.EchoBytesAsync(small)).SequenceEqual(small), "Raw payload lost.");
        Check(client.CompressionSnapshot.CompressedRequests == 0, "Compressed below threshold.");
        Check((await forward.EchoBytesAsync(payload)).SequenceEqual(payload), "Request payload mismatch.");
        Check((await reverse.GetProxy<ICompressionService>().EchoBytesAsync(payload)).SequenceEqual(payload), "Callback payload mismatch.");
        foreach (var node in new[] { server, client })
        {
            var usage = node.CompressionSnapshot;
            Check(usage.SavedBytes > 0 && usage.CompressedRequests == 1 && usage.CompressedResponses == 1, "Incorrect compression direction.");
            Check(usage.ActiveDecoders == 0 && usage.ExpandedBytes == 0 && usage.CompressedBytes == 0, "Decode lease leaked.");
        }
        Check(await peer.SetResponseCompressionAsync(false, ct) == 1, "Preference was not acknowledged.");
        await forward.EchoBytesAsync(payload);
        Check(client.CompressionSnapshot.CompressedRequests == 2 && server.CompressionSnapshot.CompressedResponses == 1,
            "Response preference affected the wrong direction.");
        var receipt = await client.UpdateCompressionAsync(new() { Enabled = false }, cancellationToken: ct);
        await forward.EchoBytesAsync(payload);
        Check(receipt.Revision == 1 && client.CompressionSnapshot.CompressedRequests == 2, "Request policy did not apply.");
        Check((await client.TryUpdateCompressionAsync(new(), expectedRevision: 0, cancellationToken: ct)).Code == RpcChangeCode.Conflict,
            "Old compression policy overwrote the current one.");
    }

    [Test]
    public async Task DirectionalIdentityAndInterceptorsSurviveIndependentSessionRemoval()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var pipe = "n5-auth-" + Guid.NewGuid().ToString("N");
        var local = SharpLinkAuthenticator.CreateServer((request, _) => ValueTask.FromResult(
            request.Payload.Span.SequenceEqual(new byte[] { 7 })
                ? SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("device", "east", ["read"]))
                : SharpLinkAuthenticationResult.Reject()));
        var remote = SharpLinkAuthenticator.CreateServer((_, _) => ValueTask.FromResult(
            SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("hub", "west", ["read"]))));
        var credentials = SharpLinkAuthenticator.CreateClient(_ => ValueTask.FromResult<ReadOnlyMemory<byte>>(new byte[] { 7 }));
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).Authenticate("api", local).Build();
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("dial", pipe).Authenticate("dial", remote, credentials).Build();
        await using var registration = await server.CreateServiceAsync<INodeV5Counter>(new Counter(1), Expose.On("api").RequireScope("read"), ct);
        await server.ReplaceInterceptorsAsync([SharpLinkInterceptorRegistration.Response<int>((value, _) => value + 10),
            SharpLinkInterceptorRegistration.ResponseMessages<int>((value, _) => value * 2)], cancellationToken: ct);
        await client.ReplaceInterceptorsAsync([SharpLinkInterceptorRegistration.Response<int>((value, _) => value + 20)],
            outbound: true, cancellationToken: ct);
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var first = await client.ConnectAsync("dial", ct);
        var second = await client.OpenSessionAsync("dial", ct);
        Check(!client.Peers.GetEndpoint("hub", "east").TryGetSession(out _), "Cross-tenant selection.");
        Check(!client.Peers.GetEndpoint("hub", "west", "admin").TryGetSession(out _), "Scope mismatch.");
        var target = client.Peers.GetEndpoint("hub", "west", "read").CreateProxy<INodeV5Counter>();
        await target.PrepareAsync(TimeSpan.FromSeconds(2), ct);
        Check(await target.Service.Add(11, ct) == 42, "One interceptor direction was skipped.");
        var pinned = first.GetProxy<INodeV5Counter>();
        await first.DisposeAsync();
        await ExpectAsync<SharpLinkException>(() => pinned.Add(11, ct).AsTask(), e => e.Code == SharpLinkErrorCode.Unavailable);
        Check(second.IsActive && await target.Service.Add(11, ct) == 42, "Identity proxy did not retain its prepared subset.");
        await using var stream = target.Service.Count(2, ct).GetAsyncEnumerator(ct);
        Check(await stream.MoveNextAsync() && stream.Current == 2, "Initial stream transform absent.");
        var update = await server.ReplaceInterceptorsAsync([], cancellationToken: ct);
        Check(!update.Retirement.ReferencesReleased, "Interceptor chain retired while in use.");
        Check(await stream.MoveNextAsync() && stream.Current == 4, "Interceptor chain changed midstream.");
        Check(!await stream.MoveNextAsync(), "Unexpected item.");
        await update.Retirement.WaitAsync(ct);
        Check(await target.Service.Add(11, ct) == 32, "New request reused the retired chain.");
    }

    [Test]
    public async Task WriterReservesResponseAndControlProgressUnderPressure()
    {
        var limits = new NodeLimits { SendBytes = 1024, ControlReserve = 128, ResponseReserve = 128 };
        var duplex = new Pipe();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var writer = new PeerWriter(duplex.Writer, limits, 1024);
        var request = writer.Send(new(PeerOp.Request, 0, 1, new byte[752]));
        await ExpectAsync<SharpLinkException>(() => writer.Send(new(PeerOp.Item, 0, 1, [1, 0])),
            e => e.Code == SharpLinkErrorCode.ResourceExhausted);
        var response = writer.Send(new(PeerOp.Response, 1, 1, new byte[112]));
        var control = writer.Send(new(PeerOp.Ping, 0, 1, new byte[112]));
        var pump = writer.RunAsync(guard.Token);
        await Task.WhenAll(request, response, control).WaitAsync(guard.Token);
        var first = await PeerFrame.ReadAsync(duplex.Reader, 1024, guard.Token);
        Check(first.Kind == PeerOp.Ping, "Control lane made no progress.");
        await guard.CancelAsync();
        await ExpectAsync<OperationCanceledException>(() => pump, _ => true);
        await duplex.Reader.CompleteAsync();
        await duplex.Writer.CompleteAsync();
    }
}
