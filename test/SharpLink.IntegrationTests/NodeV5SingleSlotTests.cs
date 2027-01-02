using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using SharpLink.DynamicClient;
using SharpLink.DynamicClient.Emit;
using SharpLink.Interop.JsonRpc;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    private sealed class SingleSlotEndpoint : INodeV5Counter, INodeV5OutputLifecycle
    {
        internal INodeV5Counter? Callback;
        internal readonly TaskCompletionSource FirstStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask<int> Add(int value, CancellationToken cancellationToken = default) => ValueTask.FromResult(value);
        public ValueTask Observe(int value) => throw new NotSupportedException();
        public IAsyncEnumerable<int> Map(IAsyncEnumerable<int> items, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public async IAsyncEnumerable<int> JoinAsync(IAsyncEnumerable<int> left, IAsyncEnumerable<int> right,
            [EnumeratorCancellation] CancellationToken token)
        {
            await using var a = left.GetAsyncEnumerator(token);
            await using var b = right.GetAsyncEnumerator(token);
            var pending = a.MoveNextAsync().AsTask();
            await FirstStarted.Task.WaitAsync(token);
            var read = await Task.WhenAll(pending, b.MoveNextAsync().AsTask());
            Check(read.All(value => value), "Missing a named input.");
            int sum = a.Current + b.Current;
            Check(!await a.MoveNextAsync(), "The first input did not half-close.");
            var next = b.MoveNextAsync().AsTask();
            yield return sum;
            if (await next)
            {
                yield return b.Current;
                Check(!await b.MoveNextAsync(), "The second input did not half-close.");
            }
        }

        public IAsyncEnumerable<int> RangeAsync(int count, CancellationToken token) => Count(count, token);

        public async IAsyncEnumerable<int> Count(int count, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            // The outer reader already granted its sole output credit. The
            // callback must finish uploading before we can use that credit.
            var source = new Counter(count);
            yield return await Callback!.Sum(source.Count(1, cancellationToken), source.Count(0, cancellationToken),
                cancellationToken);
        }

        public async ValueTask<int> Sum(IAsyncEnumerable<int> first, IAsyncEnumerable<int> second,
            CancellationToken cancellationToken = default)
        {
            int sum = 0;
            await foreach (int value in JoinAsync(first, second, cancellationToken)) sum += value;
            return sum;
        }
    }

    [Test]
    [Arguments("generated")]
    [Arguments("interpreted")]
    [Arguments("emit")]
    [Arguments("gateway-proxy")]
    [Arguments("gateway-mount")]
    public async Task SingleSlotAllowsReverseUploadInsideFirstOutputMoveNext(string adapter)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = guard.Token;
        var pipe = "n5-adapter-slot-" + Guid.NewGuid().ToString("N");
        var instance = new SingleSlotEndpoint();
        var accepted = new TaskCompletionSource<PeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api")
            .AllowDiscovery("api").OnPeerConnected(p => { accepted.TrySetResult(p); return default; }).Build();
        await using var service = await server.CreateServiceAsync<INodeV5OutputLifecycle>(instance, Expose.On("api"), ct);
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("hub", pipe).AllowAnonymous("hub")
            .UseLimits(new() { MaxPayloadBytes = 4096, ReceiveBytes = 4096 }).Build();
        await using var callback = await client.CreateServiceAsync<INodeV5Counter>(new Counter(0), Expose.On("hub"), ct);
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var peer = await client.OpenSessionAsync("hub", ct);
        instance.Callback = (await accepted.Task.WaitAsync(ct)).GetProxy<INodeV5Counter>();
        if (adapter == "generated")
        {
            var proxy = peer.GetProxy<INodeV5OutputLifecycle>();
            await using var output = proxy.RangeAsync(42, ct).GetAsyncEnumerator(ct);
            Check(await output.MoveNextAsync() && output.Current == 42 && !await output.MoveNextAsync(),
                "The reverse upload did not complete before the first output.");
        }
        else if (adapter is "gateway-proxy" or "gateway-mount")
            await CheckGatewayCallbackAsync(peer, adapter == "gateway-mount", ct);
        else
        {
            var view = await SharpLinkDynamicClient.CreateAsync(peer, nameof(INodeV5OutputLifecycle), ct);
            if (adapter == "interpreted")
            {
                await using var utf8 = view.BindMethod("RangeAsync").InvokeUtf8ServerStreamingAsync("[42]"u8.ToArray(), ct)
                    .GetAsyncEnumerator(ct);
                Check(await utf8.MoveNextAsync() && utf8.Current.AsSpan().SequenceEqual("42"u8) && !await utf8.MoveNextAsync(),
                    "Interpreted output blocked a reverse upload.");
            }
            else
            {
                using var emit = view.CreatePlan(DynamicExecutionPolicy.EmitRequired, new SharpLinkEmitProvider());
                var method = emit.BindMethod("RangeAsync");
                await using var objects = method.InvokeServerStreamingAsync(method.CreateArguments(42), ct).GetAsyncEnumerator(ct);
                Check(await objects.MoveNextAsync() && objects.Current is 42 && !await objects.MoveNextAsync(),
                    "Emitted output blocked a reverse upload.");
            }
        }
        Check(peer.ReservedStreamBytes == 0 && await instance.Callback.Add(42, ct) == 42, "The callback retained a slot.");
    }

    private static async Task CheckGatewayCallbackAsync(PeerSession peer, bool mount, CancellationToken ct)
    {
        await using var gateway = new JsonRpcBridgeDispatcher(new JsonRpcBridgeOptions { StreamWindow = 1 });
        string name = mount ? typeof(INodeV5OutputLifecycle).FullName! : nameof(INodeV5OutputLifecycle);
        if (mount) await gateway.MountSchemasAsync(peer, [name], ct);
        else
        {
            var proxy = peer.CreateProxy<INodeV5OutputLifecycle>();
            await proxy.PrepareAsync(TimeSpan.FromSeconds(5), ct);
            gateway.RegisterProxy(proxy);
        }

        var items = new List<int>();
        var session = new JsonRpcBridgeDispatcher.Session(gateway, "single-slot", null, send: (message, _) =>
        {
            using var frame = JsonDocument.Parse(message);
            if (frame.RootElement.GetProperty("method").ValueEquals("$/stream/item"))
                items.Add(frame.RootElement.GetProperty("params").GetProperty("data").GetInt32());
            return default;
        });
        await session.DispatchAsync("""
            {"jsonrpc":"2.0","id":1,"method":"sharplink.capabilities","params":{"extensions":["streams/1"],"window":1,"maxActiveStreams":4,"maxItemBytes":4096}}
            """u8.ToArray(), ct);
        var request = $$$"""
            {"jsonrpc":"2.0","id":2,"method":"{{{name}}}.RangeAsync","params":[42],"_meta":{"streams":{"version":1,"call":"d:1","inputs":[],"outputCredit":1} }}
            """;
        using var response = JsonDocument.Parse((await session.DispatchAsync(Encoding.UTF8.GetBytes(request), ct))!);
        Check(response.RootElement.GetProperty("result").GetProperty("count").GetInt32() == 1 && items.SequenceEqual([42]),
            "A forwarded stream blocked the reverse upload.");
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    public async Task SingleSlotDecidesBothNamedInputReadsWithoutWaitingForAnUnrelatedGrant(bool duplex, bool compressed)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = guard.Token;
        var pipe = "n5-named-slot-" + Guid.NewGuid().ToString("N");
        var builder = new SharpLinkRuntimeContextBuilder();
        if (compressed) builder.Configure(o => o.Compression.Providers.Add(new TestCompressionProvider()));
        using var runtime = builder.Build();
        var instance = new SingleSlotEndpoint();
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api")
            .UseRuntimeContext(runtime).UseLimits(new() { MaxPayloadBytes = 4096, ReceiveBytes = 4096 }).Build();
        await using var service = await server.CreateServiceAsync<INodeV5Counter>(instance, Expose.On("api"), ct);
        await using var outputs = await server.CreateServiceAsync<INodeV5OutputLifecycle>(instance, Expose.On("api"), ct);
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("hub", pipe).AllowAnonymous("hub")
            .UseRuntimeContext(runtime).UseLimits(new() { MaxPayloadBytes = 4096, ReceiveBytes = 4096 }).Build();
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var peer = await client.OpenSessionAsync("hub", ct);
        var proxy = peer.GetProxy<INodeV5Counter>();
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstStopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async IAsyncEnumerable<int> First([EnumeratorCancellation] CancellationToken token = default)
        {
            try
            {
                instance.FirstStarted.TrySetResult();
                await secondStarted.Task.WaitAsync(token);
                yield return 40;
            }
            finally { firstStopped.TrySetResult(); }
        }
        async IAsyncEnumerable<int> Second()
        {
            await Task.Yield();
            Check(server.Peers.Sessions.Single().ReservedStreamBytes == 4096, "Independent grants exceeded one slot.");
            secondStarted.TrySetResult();
            yield return 2;
            if (duplex)
            {
                await resume.Task.WaitAsync(ct);
                resumed.TrySetResult();
                yield return 3;
            }
        }
        if (duplex)
        {
            var output = peer.GetProxy<INodeV5OutputLifecycle>().JoinAsync(First(), Second(), ct);
            await using var reader = output.GetAsyncEnumerator(ct);
            Check(await reader.MoveNextAsync() && reader.Current == 42, "Lost the first duplex output.");
            resume.TrySetResult();
            await resumed.Task.WaitAsync(ct);
            Check(await reader.MoveNextAsync() && reader.Current == 3 && !await reader.MoveNextAsync(),
                "The sibling input did not continue across the first half-close.");
        }
        else if (compressed)
        {
            // No fixed encoded size was negotiated. Two full-width reservations
            // cannot coexist. The handler awaits both reads with Task.WhenAll.
            await ExpectAsync<SharpLinkException>(() => proxy.Sum(First(), Second(), ct).AsTask(),
                e => e.Code == SharpLinkErrorCode.ResourceExhausted);
            Check(!secondStarted.Task.IsCompleted && peer.CompressionProfile != null, "A second full grant escaped.");
        }
        else Check(await proxy.Sum(First(), Second(), ct) == 42, "A named stream waited for unrelated credit.");
        await firstStopped.Task.WaitAsync(ct);
        Check(client.CompressionSnapshot == default && server.CompressionSnapshot == default,
            "The named stream held a decoder or expansion.");
        Check(server.Peers.Sessions.Single().ReservedStreamBytes == 0 && await proxy.Add(42, ct) == 42,
            "Named inputs retained a slot.");
    }

    [Test]
    [Arguments(5)]
    [Arguments(6)]
    public async Task SingleSlotCountsTheStreamIdAndUsesOnlyAvailableRemainder(int spare)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = guard.Token;
        var pipe = "n5-remainder-" + Guid.NewGuid().ToString("N");
        var accepted = new TaskCompletionSource<PeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api")
            .OnPeerConnected(p => { accepted.TrySetResult(p); return default; }).Build();
        await using var service = await server.CreateServiceAsync<ICompressionService>(new CompressionService(),
            Expose.On("api"), ct);
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("hub", pipe).AllowAnonymous("hub")
            .UseLimits(new() { MaxPayloadBytes = 4096, ReceiveBytes = 4096 + spare }).Build();
        await using var callback = await client.CreateServiceAsync<INodeV5Counter>(new Counter(0), Expose.On("hub"), ct);
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var peer = await client.OpenSessionAsync("hub", ct);
        var reverse = (await accepted.Task.WaitAsync(ct)).GetProxy<INodeV5Counter>();
        var proxy = peer.GetProxy<ICompressionService>();
        int pulls = 0;
        async IAsyncEnumerable<int> Item()
        {
            await Task.Yield();
            ++pulls;
            Check(peer.ReservedStreamBytes == 4096 + 6, "A scalar grant used the wrong body width.");
            yield return 42;
        }
        async IAsyncEnumerable<byte[]> Upload()
        {
            // The duplex echo needs a full byte[] grant before reading this upload.
            Check(peer.ReservedStreamBytes == 4096, "A variable-width grant was undersized.");
            var nested = reverse.Sum(Item(), new Counter(0).Count(0, ct), ct).AsTask();
            if (spare == 6)
                Check(await nested == 42 && pulls == 1, "The remaining six bytes did not carry a scalar.");
            else
            {
                await ExpectAsync<SharpLinkException>(() => nested, e => e.Code == SharpLinkErrorCode.ResourceExhausted);
                Check(pulls == 0, "A credit was issued for an item larger than the remaining capacity.");
            }
            Check(peer.ReservedStreamBytes == 4096, "The inner call released the outer grant.");
            yield return new byte[4000];
        }

        await using var echo = proxy.DuplexBytesAsync(Upload()).GetAsyncEnumerator(ct);
        Check(await echo.MoveNextAsync() && echo.Current.Length == 4000 && !await echo.MoveNextAsync(),
            "The outer stream failed after the nested capacity decision.");
        Check(peer.ReservedStreamBytes == 0 && await reverse.Add(42, ct) == 42, "The session did not recover.");
    }

    [Test]
    public async Task SingleSlotKeepsIndependentFullWidthReadersQueuedAcrossRejectionAndCancellation()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = guard.Token;
        var requests = new Pipe();
        var replies = new Pipe();
        await using var remote = new DrainPipe(replies, requests);
        await using var node = SharpLinkNode.CreateBuilder()
            .UseLimits(new() { MaxPayloadBytes = 4194304, ReceiveBytes = 4194304 })
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(requests, replies))).AllowAnonymous("wire").Build();
        var wire = new WirePeer(remote, ct);
        await using var peer = await OpenBudgetPeerAsync(node, wire, ct);
        var contract = node.ResolveContract(typeof(ICompressionService)).Contract;
        var proxy = peer.GetProxy<ICompressionService>();
        await using var holder = proxy.DownloadBytesAsync(0, 1).GetAsyncEnumerator(ct);
        var first = holder.MoveNextAsync().AsTask();
        await wire.GrantAsync(0, 1, contract, 0x1000001);
        await wire.ReadAsync(4, 0, 1);
        (await wire.ReadAsync(9, 0, 1)).End([0, 0]);

        await using var rejected = proxy.DownloadBytesAsync(0, 1).GetAsyncEnumerator(ct);
        var rejection = rejected.MoveNextAsync().AsTask();
        await wire.ReadAsync(4, 0, 2);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await using var cancelled = proxy.DownloadBytesAsync(0, 1).GetAsyncEnumerator(stop.Token);
        var cancellation = cancelled.MoveNextAsync().AsTask();
        await wire.ReadAsync(4, 0, 3);
        await using var queued = proxy.DownloadBytesAsync(0, 1).GetAsyncEnumerator(ct);
        var pending = queued.MoveNextAsync().AsTask();
        await wire.ReadAsync(4, 0, 4);

        await wire.WriteAsync(5, 0, 2, [9, 0, 0, 0, 0, 0, 0, 0]);
        await ExpectAsync<SharpLinkException>(() => rejection.WaitAsync(ct),
            e => e.Code == SharpLinkErrorCode.ResourceExhausted);
        await stop.CancelAsync();
        await ExpectAsync<OperationCanceledException>(() => cancellation.WaitAsync(ct), _ => !ct.IsCancellationRequested);
        (await wire.ReadAsync(6, 0, 3)).End([]);
        await wire.WriteAsync(14, 1, 1, [42]);
        (await wire.ReadAsync(15, 1, 1)).End([42]);
        Check(!pending.IsCompleted && peer.ReservedStreamBytes == node.Limits.ReceiveBytes,
            "A waiter consumed another stream's reservation.");

        await wire.WriteAsync(8, 0, 1, [0, 0]);
        await wire.WriteAsync(5, 0, 1, new byte[8]);
        Check(!await first.WaitAsync(ct), "Unexpected item for the holder.");
        (await wire.ReadAsync(9, 0, 4)).End([0, 0]);
        await wire.WriteAsync(8, 0, 4, [0, 0]);
        await wire.WriteAsync(5, 0, 4, new byte[8]);
        Check(!await pending.WaitAsync(ct) && peer.ReservedStreamBytes == 0 && peer.IsActive,
            "The remaining waiter failed to receive its own grant.");
        peer.Abort();
    }

    private sealed class PausedItemDecoder(CancellationToken guard) : ISharpLinkCompressionProvider
    {
        private readonly TestCompressionProvider _inner = new();
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string WireProfile => _inner.WireProfile;
        public bool TryCompress(ReadOnlySequence<byte> input, IBufferWriter<byte> output, int maxOutputBytes,
            CancellationToken cancellationToken = default)
            => _inner.TryCompress(input, output, maxOutputBytes, cancellationToken);
        public void Decompress(ReadOnlySequence<byte> input, IBufferWriter<byte> output, int maxOutputBytes,
            CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            Release.Task.Wait(guard);
            _inner.Decompress(input, output, maxOutputBytes, cancellationToken);
        }
    }

    [Test]
    public Task SingleSlotSurvivesDisconnectUntilAnActiveItemDecoderExits()
        => CheckPausedDecoderTerminalAsync(cancelFirst: null);

    [Test]
    [NotInParallel]
    [Arguments(true)]
    [Arguments(false)]
    public Task PausedItemDecoderKeepsTheFirstOfCancellationAndDisconnect(bool cancelFirst)
        => CheckPausedDecoderTerminalAsync(cancelFirst);

    [Test]
    [NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public Task InterceptedDecoderKeepsTheFirstOfCancellationAndDisconnect(bool cancelFirst)
        => CheckPausedDecoderTerminalAsync(cancelFirst, intercept: true);

    private static async Task CheckPausedDecoderTerminalAsync(bool? cancelFirst, bool intercept = false)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var decoder = new PausedItemDecoder(ct);
        using var runtime = new SharpLinkRuntimeContextBuilder().Configure(o => o.Compression.Providers.Add(decoder)).Build();
        var pipe = "n5-decode-slot-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api")
            .UseRuntimeContext(runtime).Build();
        await using var service = await server.CreateServiceAsync<ICompressionService>(new CompressionService(),
            Expose.On("api"), ct);
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("hub", pipe).AllowAnonymous("hub")
            .UseRuntimeContext(runtime).UseLimits(new() { MaxPayloadBytes = 4096, ReceiveBytes = 4096 }).Build();
        if (intercept)
            await client.ReplaceInterceptorsAsync(
                [SharpLinkInterceptorRegistration.ResponseMessages<byte[]>(static (value, _) => value)],
                outbound: true, cancellationToken: ct);
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var peer = await client.OpenSessionAsync("hub", ct);
        using var caller = new CancellationTokenSource();
        using var samples = cancelFirst.HasValue ? new FailureSamples() : null;
        await using var output = peer.GetProxy<ICompressionService>().DownloadBytesAsync(1, 2048)
            .GetAsyncEnumerator(cancelFirst.HasValue ? caller.Token : ct);
        var pending = output.MoveNextAsync().AsTask();
        ChangeReceipt? replaced = null;
        try
        {
            await decoder.Entered.Task.WaitAsync(ct);
            // Let both signals arrive before the item reader resumes. Completion
            // includes the disconnect notification for every outstanding call.
            if (cancelFirst == true)
            {
                caller.Cancel();
                // Cancellation alone must end the observer without waiting for
                // a fault, the decoder or the peer's completion.
                if (intercept) await CheckResultAsync();
            }
            peer.Abort();
            await peer.Completion.WaitAsync(ct);
            if (cancelFirst == false) caller.Cancel();
            if (intercept)
            {
                // The budget must release the observer even while the decoder
                // owns the buffer and the intercepted MoveNext is still running.
                if (cancelFirst == false) await CheckResultAsync();
                replaced = await client.ReplaceInterceptorsAsync([], outbound: true, cancellationToken: ct);
                Check(replaced.Retirement.RemainingStreams > 0, "The blocked decoder lost its pipeline.");
            }
            Check(peer.ReservedStreamBytes == 4096 &&
                client.CompressionSnapshot is { ActiveDecoders: 1, CompressedBytes: > 0, ExpandedBytes: > 0 },
                "Disconnect released the item while it was being decoded.");
        }
        finally { decoder.Release.TrySetResult(); }
        if (replaced != null) await replaced.Retirement.WaitAsync(ct);
        else await CheckResultAsync();
        if (samples != null)
        {
            var code = cancelFirst == true ? SharpLinkErrorCode.Cancelled : SharpLinkErrorCode.Unavailable;
            var source = cancelFirst == true ? "caller" : "transport";
            CheckFailureEvent(samples.Calls.Single(), code, "Stream", source, true);
            CheckFailureEvent(samples.Attempts.Single(), code, "Stream", source, true);
        }
        Check(peer.ReservedStreamBytes == 0 && client.CompressionSnapshot == default,
            "The decoder failed to return its reservations after disconnect.");

        Task CheckResultAsync() => cancelFirst == true
            ? ExpectAsync<OperationCanceledException>(() => pending.WaitAsync(ct), e => e.CancellationToken == caller.Token)
            : ExpectAsync<RpcDeliveryException>(() => pending.WaitAsync(ct), e => e.OutcomeUnknown);
    }
}
