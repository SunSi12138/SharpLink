using System.Text.Json.Nodes;
using SharpLink.DynamicClient;
using SharpLink.DynamicClient.Emit;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    public async Task PausedScalarReadersShareOneReservationAndReleaseItOnCancellationOrDisconnect()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var pipe = "n5-batch-" + Guid.NewGuid().ToString("N");
        var instance = new Counter(0);
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api").Build();
        await using var registration = await server.CreateServiceAsync<INodeV5Counter>(instance, Expose.On("api"), ct);
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("hub", pipe).AllowAnonymous("hub")
            .UseLimits(new() { MaxPayloadBytes = 4096, ReceiveBytes = 8192 }).Build();
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var peer = await client.OpenSessionAsync("hub", ct);
        var proxy = peer.GetProxy<INodeV5Counter>();
        using var pause = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await using var a = proxy.Count(100, pause.Token).GetAsyncEnumerator(pause.Token);
        using var cancelSecond = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await using var b = proxy.Count(100, cancelSecond.Token).GetAsyncEnumerator(cancelSecond.Token);
        foreach (var reader in new[] { a, b })
            Check(await reader.MoveNextAsync() && reader.Current == 0, "Missing initial scalar.");
        Check(instance.Produced == 2 && peer.ReservedStreamBytes == 0, "First read prefetched without demand.");
        foreach (var reader in new[] { a, b })
            Check(await reader.MoveNextAsync() && reader.Current == 1, "Missing scalar after resume.");
        while (Volatile.Read(ref instance.Produced) < 34) await Task.Delay(5, ct);
        Check(instance.Produced == 34 && peer.ReservedStreamBytes == 4096, "Paused readers exceeded their shared window.");

        // There is still a full window for a different reader.
        await using (var next = proxy.Count(1, ct).GetAsyncEnumerator(ct))
            Check(await next.MoveNextAsync() && next.Current == 0 && !await next.MoveNextAsync(), "Unrelated stream blocked.");
        await pause.CancelAsync();
        while (server.AdmissionSnapshot.Active != 1) await Task.Delay(5, ct);
        Check(peer.ReservedStreamBytes == 4096 && await proxy.Add(42, ct) == 42,
            "Cancellation reclaimed another reader's reservation.");
        // Neither paused reader is advanced or disposed before this assertion.
        await cancelSecond.CancelAsync();
        while (server.AdmissionSnapshot.Active != 0 || peer.ReservedStreamBytes != 0) await Task.Delay(5, ct);
        Check(await proxy.Add(42, ct) == 42, "Paused cancellation did not leave a reusable session.");

        await using var disconnected = proxy.Count(100, ct).GetAsyncEnumerator(ct);
        Check(await disconnected.MoveNextAsync() && await disconnected.MoveNextAsync() && peer.ReservedStreamBytes == 4096,
            "Expected a live batch before disconnect.");
        peer.Abort();
        await peer.Completion.WaitAsync(ct);
        Check(peer.ReservedStreamBytes == 0, "Disconnect retained a paused batch.");
    }

    [Test]
    public async Task SingleWindowOrCompressionPreservesOneCreditEvenAfterTheReaderResumes()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        foreach (bool compressed in new[] { false, true })
        {
            var pipe = "n5-strict-" + Guid.NewGuid().ToString("N");
            var runtimeBuilder = new SharpLinkRuntimeContextBuilder();
            if (compressed) runtimeBuilder.Configure(options => options.Compression.Providers.Add(new TestCompressionProvider()));
            using var runtime = runtimeBuilder.Build();
            var instance = new Counter(0);
            await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe)
                .UseRuntimeContext(runtime).AllowAnonymous("api").Build();
            await using var registration = await server.CreateServiceAsync<INodeV5Counter>(instance, Expose.On("api"), ct);
            await using var client = SharpLinkNode.CreateBuilder().DialPipe("hub", pipe).UseRuntimeContext(runtime)
                .AllowAnonymous("hub").UseLimits(new() { MaxPayloadBytes = 4096, ReceiveBytes = compressed ? 8192 : 4096 }).Build();
            await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
            var peer = await client.OpenSessionAsync("hub", ct);
            Check((peer.CompressionProfile != null) == compressed, "Wrong compression mode.");
            var proxy = peer.GetProxy<INodeV5Counter>();
            await using var reader = proxy.Count(100, ct).GetAsyncEnumerator(ct);
            Check(await reader.MoveNextAsync() && await reader.MoveNextAsync(), "Missing singleton items.");
            Check(await proxy.Add(42, ct) == 42 && instance.Produced == 2 && peer.ReservedStreamBytes == 0,
                "A full-window stream granted more than one item.");
        }
    }

    [Test]
    public async Task NativeScalarReadersAcceptInterpretedAndEmittedWritersAcrossSeveralCreditWindows()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = guard.Token;
        var pipe = "n5-adapter-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe)
            .AllowAnonymous("api").AllowDiscovery("api").Build();
        await using var registration = await server.CreateServiceAsync<IEmitV5>(new EmitV5Service(), Expose.On("api"), ct);
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("hub", pipe).AllowAnonymous("hub").Build();
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var peer = await client.OpenSessionAsync("hub", ct);
        var view = await SharpLinkDynamicClient.CreateAsync(peer, nameof(IEmitV5), ct);
        const int expected = 5 + 4 * (35 * 36 / 2);
        var json = await view.InvokeNodeClientStreamingAsync("SumAsync",
            new Dictionary<string, IAsyncEnumerable<JsonNode?>>
            {
                ["left"] = Items<JsonNode?>(i => i),
                ["right"] = Items<JsonNode?>(i => i)
            }, new JsonObject { ["offset"] = 5 }, cancellationToken: ct);
        Check(json?.GetValue<int>() == expected, "The native receiver rejected a JSON scalar adapter.");

        using var plan = view.CreatePlan(DynamicExecutionPolicy.EmitRequired, new SharpLinkEmitProvider());
        var sum = plan.BindMethod("SumAsync");
        var result = await sum.InvokeClientStreamingAsync(sum.CreateArguments(5),
            new Dictionary<string, IAsyncEnumerable<object?>>
            {
                ["left"] = Items<object?>(i => i),
                ["right"] = Items<object?>(i => i)
            }, ct);
        Check(result is int value && value == expected, "The native receiver rejected an emitted scalar adapter.");
        Check(peer.IsActive && server.Peers.Sessions.Single().ReservedStreamBytes == 0,
            "A completed adapted input retained its grant.");

        static async IAsyncEnumerable<T> Items<T>(Func<int, T> project)
        {
            await Task.Yield();
            for (int i = 1; i <= 35; i++) yield return project(i);
        }
    }

    private sealed class BatchEndpoint(Func<int> reserved) : INodeV5Counter
    {
        public ValueTask<int> Add(int value, CancellationToken cancellationToken = default) => ValueTask.FromResult(value);
        public ValueTask Observe(int value) => throw new NotSupportedException();

        public async IAsyncEnumerable<int> Count(int count, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            for (int i = 0; i < count; i++) yield return i;
            throw new InvalidOperationException("Failed within the granted window.");
        }

        public async ValueTask<int> Sum(IAsyncEnumerable<int> first, IAsyncEnumerable<int> second,
            CancellationToken cancellationToken = default)
        {
            using var quit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            await using var paused = first.GetAsyncEnumerator(quit.Token);
            Check(await paused.MoveNextAsync() && paused.Current == 0 && await paused.MoveNextAsync() && paused.Current == 1,
                "The first named input lost its prefix.");
            Check(reserved() == 4096, "Expected a live input batch before cancellation.");
            await quit.CancelAsync();
            Check(reserved() == 0, "A cancelled named input kept credit until disposal.");
            int total = 0;
            await foreach (int i in second.WithCancellation(cancellationToken)) total += i;
            return total;
        }

        public async IAsyncEnumerable<int> Map(IAsyncEnumerable<int> items,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await foreach (var i in items.WithCancellation(cancellationToken)) yield return i;
        }
    }

    [Test]
    public async Task BatchedStreamsDrainAnOrderedErrorPrefixAndKeepIndependentNamedInputsAndDuplexProgress()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var pipe = "n5-prefix-" + Guid.NewGuid().ToString("N");
        var limits = new NodeLimits { MaxPayloadBytes = 4096, ReceiveBytes = 8192 };
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe)
            .UseLimits(limits).AllowAnonymous("api").Build();
        var service = new BatchEndpoint(() => server.Peers.Sessions.Single().ReservedStreamBytes);
        await using var registration = await server.CreateServiceAsync<INodeV5Counter>(service, Expose.On("api"), ct);
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("hub", pipe).AllowAnonymous("hub").UseLimits(limits).Build();
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var peer = await client.OpenSessionAsync("hub", ct);
        var proxy = peer.GetProxy<INodeV5Counter>();
        await using (var failing = proxy.Count(9, ct).GetAsyncEnumerator(ct))
        {
            for (int i = 0; i < 9; i++)
                Check(await failing.MoveNextAsync() && failing.Current == i, "Terminal error overtook an item.");
            await ExpectAsync<SharpLinkException>(() => failing.MoveNextAsync().AsTask(),
                error => error.Code == SharpLinkErrorCode.RemoteError);
        }
        var source = new Counter(0);
        Check(await proxy.Sum(source.Count(100, ct), source.Count(128, ct), ct) == 127 * 128 / 2,
            "Abandoning one named input interrupted the next slot.");
        int expected = 0;
        await foreach (int item in proxy.Map(source.Count(128, ct), ct))
            Check(item == expected++, "Duplex items were lost or reordered.");
        Check(expected == 128 && peer.ReservedStreamBytes == 0 && server.Peers.Sessions.Single().ReservedStreamBytes == 0,
            "A completed stream retained buffered data.");
        Check(await proxy.Add(42, ct) == 42, "Stream termination poisoned the session.");
    }
}
