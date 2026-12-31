using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    public async Task ExpandedByteReservationSurvivesDecoderExitAndFailuresDoNotLeak()
    {
        await using var node = SharpLinkNode.CreateBuilder().UseLimits(new()
        {
            MaxExpandedBytes = 4096,
            MaxDecoders = 1
        }).Build();
        var provider = new TestCompressionProvider();
        var data = new ArrayBufferWriter<byte>();
        Check(provider.TryCompress(new ReadOnlySequence<byte>(new byte[4096]), data, 4096), "Compression failed.");
        var decoded = node.Expand(provider, data.WrittenMemory, 4096, default);
        try
        {
            Check(decoded.Bytes.Length == 4096 &&
                node.CompressionSnapshot is { ActiveDecoders: 0, CompressedBytes: 0, ExpandedBytes: 4096 },
                "Decoder completion released bytes before their consumer.");
            await ExpectAsync<SharpLinkException>(() =>
            {
                using var extra = node.Expand(provider, data.WrittenMemory, 4096, default);
                return Task.CompletedTask;
            }, e => e.Code == SharpLinkErrorCode.ResourceExhausted);
        }
        finally { decoded.Dispose(); }
        decoded.Dispose();
        await ExpectAsync<SharpLinkException>(() =>
        {
            using var bad = node.Expand(provider, data.WrittenMemory[..3], 4096, default);
            return Task.CompletedTask;
        }, e => e.Code == SharpLinkErrorCode.DataLoss);
        await ExpectAsync<OperationCanceledException>(() =>
        {
            using var cancelled = node.Expand(provider, data.WrittenMemory, 4096, new CancellationToken(true));
            return Task.CompletedTask;
        }, _ => true);
        Check(node.CompressionSnapshot is { ActiveDecoders: 0, CompressedBytes: 0, ExpandedBytes: 0 },
            "Failed or cancelled expansion leaked capacity.");
    }

    [Test]
    public async Task ExpiredIdentityFreesOnlySessionSlotAndOldProxyStaysRetired()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        var clock = new ManualTimeProvider();
        using var runtime = new SharpLinkRuntimeContextBuilder().UseTimeProvider(clock).Build();
        var verifier = SharpLinkAuthenticator.CreateServer((_, _) => ValueTask.FromResult(
            SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("user",
                expiresAt: clock.GetUtcNow().AddMinutes(1)))));
        var credentials = SharpLinkAuthenticator.CreateClient(_ => ValueTask.FromResult<ReadOnlyMemory<byte>>(new byte[] { 1 }));
        var pipe = "n5-expiry-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().UseRuntimeContext(runtime)
            .ListenPipe("api", pipe).Authenticate("api", verifier).UseLimits(new() { MaxSessions = 1 }).Build();
        await using var registration = await server.CreateServiceAsync<INodeV5Counter>(new Counter(1), Expose.On("api"), ct);
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("hub", pipe).UseCredentials("hub", credentials).Build();
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var first = await client.ConnectAsync("hub", ct);
        var proxy = first.GetProxy<INodeV5Counter>();
        Check(await proxy.Add(41, ct) == 42, "Credential was not active.");
        var accepted = server.Peers.Sessions.Single();
        clock.Advance(TimeSpan.FromMinutes(1));
        await Task.WhenAll(first.Completion, accepted.Completion).WaitAsync(ct);
        var second = await client.ConnectAsync("hub", ct);
        Check(second.SessionId != first.SessionId && await second.GetProxy<INodeV5Counter>().Add(41, ct) == 42,
            "Expired session kept the only available slot.");
        await ExpectAsync<SharpLinkException>(() => proxy.Add(41, ct).AsTask(), e => e.Code == SharpLinkErrorCode.Unavailable);
    }
}
