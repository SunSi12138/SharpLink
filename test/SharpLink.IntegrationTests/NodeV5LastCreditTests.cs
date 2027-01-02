using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using SharpLink.DynamicClient;
using SharpLink.DynamicClient.Emit;
using SharpLink.Interop.JsonRpc;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    [Arguments("generated", false)]
    [Arguments("generated", true)]
    [Arguments("interpreted", false)]
    [Arguments("interpreted", true)]
    [Arguments("emit", false)]
    [Arguments("emit", true)]
    [Arguments("gateway", false)]
    [Arguments("gateway", true)]
    [Arguments("gateway-flushing", true)]
    public async Task DuplexHalfCloseAndLastCreditHaveOneTerminalAcrossAdapters(string adapter, bool cancel)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var pipe = "n5-last-" + Guid.NewGuid().ToString("N");
        var limits = new NodeLimits { MaxPayloadBytes = 4096, ReceiveBytes = 4096 };
        var instance = new SingleSlotEndpoint();
        instance.FirstStarted.SetResult();
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe)
            .AllowAnonymous("api").AllowDiscovery("api").UseLimits(limits).Build();
        await using var service = await server.CreateServiceAsync<INodeV5OutputLifecycle>(instance, Expose.On("api"), ct);
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("hub", pipe).AllowAnonymous("hub").UseLimits(limits).Build();
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var peer = await client.OpenSessionAsync("hub", ct);
        if (adapter is "gateway" or "gateway-flushing")
            await GatewayLastCreditAsync(peer, cancel, adapter == "gateway-flushing", ct);
        else if (adapter == "generated")
        {
            var proxy = peer.GetProxy<INodeV5OutputLifecycle>();
            await Replay<int>((a, b) => proxy.JoinAsync(a, b, ct), i => i, i => i);
        }
        else
        {
            var view = await SharpLinkDynamicClient.CreateAsync(peer, nameof(INodeV5OutputLifecycle), ct);
            if (adapter == "interpreted")
            {
                var join = view.BindMethod("JoinAsync");
                await Replay<JsonNode?>((a, b) => join.InvokeNodeDuplexAsync(null, OutputInputs(a, b), ct),
                    i => JsonValue.Create(i), n => n!.GetValue<int>());
            }
            else
            {
                using var plan = view.CreatePlan(DynamicExecutionPolicy.EmitRequired, new SharpLinkEmitProvider());
                var join = plan.BindMethod("JoinAsync");
                await Replay<object?>((a, b) => join.InvokeDuplexAsync(null, OutputInputs(a, b), ct), i => i, n => (int)n!);
            }
        }
        while (server.AdmissionSnapshot.Active != 0 || peer.ReservedStreamBytes != 0 ||
               server.Peers.Sessions.Single().ReservedStreamBytes != 0) await Task.Delay(5, ct);
        Check(peer.IsActive, "Ending one duplex call closed the shared session.");

        async Task Replay<T>(Func<IAsyncEnumerable<T>, IAsyncEnumerable<T>, IAsyncEnumerable<T>> invoke,
            Func<int, T> encode, Func<T, int> decode)
        {
            using var readerStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var last = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var disposed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var reader = invoke(Left(), Right()).GetAsyncEnumerator(readerStop.Token);
            Check(await reader.MoveNextAsync() && decode(reader.Current) == 42, "Lost the first output after left ended.");
            await second.Task.WaitAsync(ct);
            Check(!last.Task.IsCompleted, "The paused reader advanced the right input past its window.");
            Check(await reader.MoveNextAsync() && decode(reader.Current) == 3, "Lost the independent right input.");
            var terminal = reader.MoveNextAsync().AsTask();
            await last.Task.WaitAsync(ct);
            if (cancel)
            {
                await readerStop.CancelAsync();
                await ExpectAsync<OperationCanceledException>(() => terminal.WaitAsync(ct), _ => !ct.IsCancellationRequested);
            }
            else
            {
                finish.SetResult();
                Check(!await terminal.WaitAsync(ct), "An item followed the output tail.");
            }
            Check(await disposed.Task.WaitAsync(ct) == cancel, "The right producer saw the wrong terminal.");

            async IAsyncEnumerable<T> Left()
            {
                await Task.Yield();
                yield return encode(40);
            }

            async IAsyncEnumerable<T> Right([EnumeratorCancellation] CancellationToken token = default)
            {
                try
                {
                    yield return encode(2);
                    second.SetResult();
                    yield return encode(3);
                    last.SetResult();
                    await finish.Task.WaitAsync(token);
                }
                finally { disposed.SetResult(token.IsCancellationRequested); }
            }
        }
    }

    private static async Task GatewayLastCreditAsync(PeerSession peer, bool cancel, bool pauseCredit, CancellationToken ct)
    {
        var proxy = peer.CreateProxy<INodeV5OutputLifecycle>();
        await proxy.PrepareAsync(TimeSpan.FromSeconds(5), ct);
        await using var gateway = new JsonRpcBridgeDispatcher(new JsonRpcBridgeOptions { StreamWindow = 1 });
        gateway.RegisterProxy(proxy);
        var frames = Channel.CreateBounded<JsonElement>(8);
        var flushing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rightCredits = 0;
        var session = new JsonRpcBridgeDispatcher.Session(gateway, "last-credit", null, send: async (message, token) =>
        {
            using var doc = JsonDocument.Parse(message);
            var frame = doc.RootElement;
            if (frame.GetProperty("method").ValueEquals("$/stream/credit"))
            {
                CheckCredit(frame.GetProperty("params"));
                if (++rightCredits == 2 && pauseCredit)
                {
                    // The writer owns this grant, but the remote producer has not seen it.
                    flushing.SetResult();
                    await resume.Task.WaitAsync(token);
                }
            }
            Check(frames.Writer.TryWrite(frame.Clone()), "Unexpected stream traffic.");
        });
        await session.DispatchAsync("""
            {"jsonrpc":"2.0","id":1,"method":"sharplink.capabilities","params":{"extensions":["streams/1"],"window":1,"maxActiveStreams":4,"maxItemBytes":4096}}
            """u8.ToArray(), ct);
        var terminal = session.DispatchAsync("""
            {"jsonrpc":"2.0","id":2,"method":"INodeV5OutputLifecycle.JoinAsync","params":{},"_meta":{"streams":{"version":1,"call":"d:1","inputs":["right","left"],"outputCredit":1}}}
            """u8.ToArray(), ct).AsTask();
        var grants = (await ReadAsync("accepted")).GetProperty("inputCredit");
        Check(grants.GetProperty("left").GetInt32() == 1 && grants.GetProperty("right").GetInt32() == 1, "Wrong opening credit.");
        await SendAsync("item", new { call = "d:1", slot = "left", seq = 0, data = 40 });
        await SendAsync("complete", new { call = "d:1", slot = "left", count = 1 });
        await SendAsync("item", new { call = "d:1", slot = "right", seq = 0, data = 2 });
        // A pending read on right and the first output can reach the writer in either order.
        var pair = new[] { await frames.Reader.ReadAsync(ct), await frames.Reader.ReadAsync(ct) };
        CheckCredit(pair.Single(f => f.GetProperty("method").ValueEquals("$/stream/credit")).GetProperty("params"));
        CheckItem(pair.Single(f => f.GetProperty("method").ValueEquals("$/stream/item")).GetProperty("params"), 0, 42);
        await SendAsync("item", new { call = "d:1", slot = "right", seq = 1, data = 3 });
        await SendAsync("credit", new { call = "d:1", slot = "$out", credit = 1 });
        CheckItem(await ReadAsync("item"), 1, 3);
        if (pauseCredit)
        {
            try
            {
                await flushing.Task.WaitAsync(ct);
                Check(!terminal.IsCompleted && Volatile.Read(ref ActiveStreams(session)) == 1,
                    "The gateway retired the duplex call before cancellation.");
                await SendAsync("cancel", new { call = "d:1" });
                await terminal.WaitAsync(ct);
                Check(!frames.Reader.TryPeek(out _) && Volatile.Read(ref PendingCalls(peer)) == 1,
                    "Cancellation delivered the paused grant or released the blocked upload.");
            }
            finally { resume.TrySetResult(); }
        }
        CheckCredit(await ReadAsync("credit"));
        if (cancel)
        {
            if (!pauseCredit) await SendAsync("cancel", new { call = "d:1" });
        }
        else
        {
            await SendAsync("complete", new { call = "d:1", slot = "right", count = 2 });
            Check((await ReadAsync("complete")).GetProperty("count").GetInt32() == 2, "Wrong output count.");
        }
        using var response = JsonDocument.Parse((await terminal.WaitAsync(ct))!);
        var root = response.RootElement;
        Check(root.GetProperty("id").GetInt32() == 2 && (cancel
            ? root.GetProperty("error").GetProperty("code").GetInt32() == -32001
            : root.GetProperty("result").GetProperty("count").GetInt32() == 2), "Wrong duplex terminal.");
        Check(!frames.Reader.TryRead(out _) && session.BufferedStreamBytes == 0, "Gateway retained a tail or input.");
        while (Volatile.Read(ref PendingCalls(peer)) != 0 || Volatile.Read(ref ActiveStreams(session)) != 0)
            await Task.Delay(1, ct);
        Check(rightCredits == 2 && !frames.Reader.TryRead(out _) && session.BufferedStreamBytes == 0,
            "Gateway lost or duplicated credit, or retained a tail or input.");

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_pendingCalls")]
        static extern ref int PendingCalls(PeerSession peer);
        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_streamCount")]
        static extern ref int ActiveStreams(JsonRpcBridgeDispatcher.Session session);

        async Task SendAsync(string action, object parameters)
        {
            var frame = JsonSerializer.SerializeToUtf8Bytes(new { jsonrpc = "2.0", method = "$/stream/" + action, @params = parameters });
            Check(await session.DispatchAsync(frame, ct) is null, "Control notification received a response.");
        }

        async Task<JsonElement> ReadAsync(string action)
        {
            var frame = await frames.Reader.ReadAsync(ct);
            Check(frame.GetProperty("method").ValueEquals("$/stream/" + action), "Unexpected stream notification.");
            return frame.GetProperty("params");
        }

        static void CheckCredit(JsonElement p) => Check(p.GetProperty("slot").ValueEquals("right") &&
            p.GetProperty("credit").GetInt32() == 1, "Credit was returned to the wrong input.");

        static void CheckItem(JsonElement p, int seq, int value) => Check(p.GetProperty("slot").ValueEquals("$out") &&
            p.GetProperty("seq").GetInt32() == seq && p.GetProperty("data").GetInt32() == value, "Wrong output sequence.");
    }
}
