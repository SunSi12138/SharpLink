namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test, MatrixDataSource]
    public async Task CompressionChangePreservesBothDirectionsOfAnAdmittedDuplexAttempt(
        [Matrix(false, true)] bool responses, [Matrix("stop", "compete", "cancel")] string race,
        [Matrix(false, true)] bool published)
    {
        using var journal = new ChangeJournal();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var pipe = "n5-compression-change-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api")
            .ConfigureRuntime(b => b.Configure(o => o.Compression.Providers.Add(new TestCompressionProvider()))).Build();
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("dial", pipe).AllowAnonymous("dial")
            .ConfigureRuntime(b => b.Configure(o => o.Compression.Providers.Add(new TestCompressionProvider()))).Build();
        await using var service = await server.CreateServiceAsync<ICompressionService>(
            new CompressionService(), Expose.On("api"), ct);
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var peer = await client.OpenSessionAsync("dial", ct);
        var proxy = peer.GetProxy<ICompressionService>();
        var small = Enumerable.Repeat((byte)42, 1536).ToArray();
        var large = Enumerable.Repeat((byte)43, 4096).ToArray();
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // No part of the second item can be encoded before the change.
        async IAsyncEnumerable<byte[]> SendAsync()
        {
            yield return large;
            await resume.Task.WaitAsync(ct);
            yield return small;
        }

        await using var stream = proxy.DuplexBytesAsync(SendAsync()).GetAsyncEnumerator(ct);
        Task? stop;
        Action verify;
        int requests = 1, replies = 1;
        try
        {
            Check(await stream.MoveNextAsync() && stream.Current.SequenceEqual(large), "The first duplex item was lost.");
            CheckTotals();
            var sender = responses ? server : client;
            (stop, verify) = await ChangeWithCallsAsync(sender, responses ? "response" : "request", race, published,
                8192, 2048, 1024, ct);
            Check(server.AdmissionSnapshot == new NodeAdmissionSnapshot(1, 0, 1, 0),
                "The policy transition evicted the duplex attempt.");
            CheckTotals();
            if (stop == null)
            {
                // The two sizes distinguish the initial policy, B and A.
                await EchoAsync(small, !published && race != "compete");
                await EchoAsync(large, !published);
            }
        }
        finally
        {
            journal.Step("resume");
            resume.TrySetResult();
        }

        Check(await stream.MoveNextAsync() && stream.Current.SequenceEqual(small) && !await stream.MoveNextAsync(),
            "The original attempt lost its final item or terminal.");
        ++requests;
        ++replies;
        if (stop != null) await stop.WaitAsync(ct);
        await service.DisposeAsync().AsTask().WaitAsync(ct);
        CheckTotals();
        Check(peer.ReservedStreamBytes == 0 && server.AdmissionSnapshot == default,
            "Duplex completion retained stream credit or a business lease.");
        verify();
        journal.Step("after", new
        {
            peer.ReservedStreamBytes,
            server.AdmissionSnapshot.Active,
            client = client.State,
            server = server.State
        });

        async Task EchoAsync(byte[] payload, bool compressed)
        {
            Check((await proxy.EchoBytesAsync(payload).AsTask().WaitAsync(ct)).SequenceEqual(payload),
                "A new attempt did not round-trip the payload.");
            if (responses || compressed) ++requests;
            if (!responses || compressed) ++replies;
            CheckTotals();
        }

        void CheckTotals()
        {
            var sent = client.CompressionSnapshot;
            var returned = server.CompressionSnapshot;
            journal.Step("duplex", new
            {
                sent.CompressedRequests,
                returned.CompressedResponses,
                clientDecoders = sent.ActiveDecoders,
                serverDecoders = returned.ActiveDecoders,
                clientBytes = sent.CompressedBytes,
                serverBytes = returned.CompressedBytes
            });
            Check(sent.CompressedRequests == requests && sent.CompressedResponses == 0 &&
                returned.CompressedRequests == 0 && returned.CompressedResponses == replies,
                "The old attempt changed compression or a new attempt took the wrong directional policy.");
            Check(sent is { ActiveDecoders: 0, CompressedBytes: 0, ExpandedBytes: 0, SavedBytes: > 0 } &&
                returned is { ActiveDecoders: 0, CompressedBytes: 0, ExpandedBytes: 0, SavedBytes: > 0 },
                "The delivered payload retained its decoder budget or lost its compression savings.");
        }
    }
}
