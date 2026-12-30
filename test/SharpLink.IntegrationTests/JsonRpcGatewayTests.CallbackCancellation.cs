using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using SharpLink.Interop.JsonRpc;

namespace SharpLink.IntegrationTests;

public sealed partial class JsonRpcGatewayTests
{
    [Test]
    public async Task CancelledOpeningCancelsOneLateAcknowledgementAndReleasesItsSlot()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        await using var gateway = PeerGateway();
        gateway.RegisterPeerContract<IJsonGateway>(identity => identity.HasScope("read"));
        await using var app = await StartPeerHostAsync(gateway, ct);
        using var socket = CreateSocket();
        await socket.ConnectAsync(PeerAddress(app), ct);
        var proxy = (await ConnectedAsync(gateway, ct)).GetProxy<IJsonGateway>();
        var id = await CancelOpeningAsync(socket, proxy, ct);

        // There is one opening slot. Unacknowledged cancellations cannot build up
        // without bound or consume the quota for unrelated unary calls.
        await using (var blocked = proxy.RangeAsync(1, ct).GetAsyncEnumerator(ct))
            await PeerFailureAsync(blocked.MoveNextAsync().AsTask(), SharpLinkErrorCode.ResourceExhausted, ct);
        var unary = proxy.AddAsync(20, 22).AsTask();
        var request = await ReceiveAsync(socket, ct);
        Check(request.GetProperty("method").ValueEquals("IJsonGateway.AddAsync"));
        await ReplyAsync(socket, CallbackId(request), "42", ct);
        Check(await unary.WaitAsync(ct) == 42);

        await SendAsync(socket, "[" + StreamAck(id) + "," + StreamItem(0, 7) + "]", ct);
        var cancel = await ReceiveAsync(socket, ct);
        Check(cancel.GetProperty("method").ValueEquals("$/stream/cancel") &&
            cancel.GetProperty("params").GetProperty("streamId").ValueEquals("r"));
        await SendAsync(socket, StreamAck(id), ct);
        await SendAsync(socket, StreamAck("s:unknown"), ct);
        await SendAsync(socket, Add, ct);
        Check(Error(await ReceiveAsync(socket, ct)) == -32601);

        // A peer may reject a cancelled opening instead of returning a stream ID.
        var rejected = await CancelOpeningAsync(socket, proxy, ct);
        await SendAsync(socket, $$$"""
            {"jsonrpc":"2.0","id":"{{{rejected}}}","error":{"code":-32001,"message":"cancelled"}}
            """, ct);
        await SendAsync(socket, StreamAck(rejected), ct);
        await SendAsync(socket, Add, ct);
        Check(Error(await ReceiveAsync(socket, ct)) == -32601);
        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, ct);
    }

    [Test]
    public async Task LateAcknowledgementCannotCancelAnUnrelatedActiveStream()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        await using var gateway = PeerGateway(capacity: 2);
        gateway.RegisterPeerContract<IJsonGateway>(identity => identity.HasScope("read"));
        await using var app = await StartPeerHostAsync(gateway, ct);
        using var socket = CreateSocket();
        await socket.ConnectAsync(PeerAddress(app), ct);
        var proxy = (await ConnectedAsync(gateway, ct)).GetProxy<IJsonGateway>();
        await using var active = proxy.RangeAsync(1, ct).GetAsyncEnumerator(ct);
        var next = active.MoveNextAsync().AsTask();
        var id = CallbackId(await ReceiveAsync(socket, ct));
        await SendAsync(socket, StreamAck(id), ct);
        var cancelled = await CancelOpeningAsync(socket, proxy, ct);
        await SendAsync(socket, StreamAck(cancelled), ct);
        await SendAsync(socket, StreamItem(0, 42), ct);
        Check(await next.WaitAsync(ct) && active.Current == 42);
        await SendAsync(socket, """{"jsonrpc":"2.0","method":"$/stream/complete","params":{"streamId":"r","count":1}}""", ct);
        await SendAsync(socket, Add, ct);
        Check(Error(await ReceiveAsync(socket, ct)) == -32601);
        Check(!await active.MoveNextAsync());
        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, ct);
    }

    [Test]
    public async Task AcknowledgementWhileCancellationWaitsForTheWriterUsesOnlyStreamId()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var gateway = PeerGateway();
        gateway.RegisterPeerContract<IJsonGateway>(identity => identity.HasScope("read"));
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var frames = new List<JsonElement>();
        var identity = new SharpLinkAuthenticationContext("device", "fleet", ["read"]);
        var session = new JsonRpcBridgeDispatcher.Session(gateway, "delayed", identity, send: (message, token) =>
        {
            frames.Add(Parse(message));
            return frames.Count == 2 ? new ValueTask(resume.Task.WaitAsync(token)) : ValueTask.CompletedTask;
        });

        await session.RunAsync(DriveAsync, guard.Token);
        Check(frames.Count == 3 && frames[2].GetProperty("method").ValueEquals("$/stream/cancel"));
        Check(frames[2].GetProperty("params").GetProperty("streamId").ValueEquals("r"));

        async ValueTask<byte[]?> DriveAsync(CancellationToken token)
        {
            using var source = CancellationTokenSource.CreateLinkedTokenSource(token);
            var proxy = (await ConnectedAsync(gateway, token)).GetProxy<IJsonGateway>();
            await using var stream = proxy.RangeAsync(2, source.Token).GetAsyncEnumerator(source.Token);
            var first = stream.MoveNextAsync().AsTask();
            var ack = StreamAck(CallbackId(frames.Single()));
            var blocked = session.SendAsync("{}"u8.ToArray(), token).AsTask();
            try
            {
                source.Cancel();
                Check(!blocked.IsCompleted && !first.IsCompleted);
                await session.DispatchAsync(Encoding.UTF8.GetBytes(ack), token);
            }
            finally { resume.TrySetResult(); }
            await blocked.WaitAsync(token);
            await ExpectOpeningCancellationAsync(first, token);
            return null;
        }
    }

    [Test]
    public async Task AbandonedAcknowledgementsExpireAndFreeOpeningCapacity()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var lifetime = TimeSpan.FromSeconds(1);
        await using var gateway = new JsonRpcBridgeDispatcher(new JsonRpcBridgeOptions
        {
            RequestTimeout = lifetime,
            MaxPendingCallbacks = 1
        });
        gateway.RegisterPeerContract<IJsonGateway>(identity => identity.HasScope("read"));
        var frames = new List<JsonElement>();
        var identity = new SharpLinkAuthenticationContext("device", "fleet", ["read"]);
        var session = new JsonRpcBridgeDispatcher.Session(gateway, "expiry", identity, send: (message, _) =>
        {
            frames.Add(Parse(message));
            return ValueTask.CompletedTask;
        });
        await session.RunAsync(DriveAsync, guard.Token);

        async ValueTask<byte[]?> DriveAsync(CancellationToken token)
        {
            var proxy = (await ConnectedAsync(gateway, token)).GetProxy<IJsonGateway>();
            var first = await CancelAsync();
            await Task.Delay(lifetime + TimeSpan.FromMilliseconds(100), token);
            // An unmatched ID cannot permanently exhaust the sole opening slot.
            var second = await CancelAsync();
            Check(frames.Count == 4 && first != second);
            await session.DispatchAsync(Encoding.UTF8.GetBytes(StreamAck(first)), token);
            Check(frames.Count == 4);
            await session.DispatchAsync(Encoding.UTF8.GetBytes(StreamAck(second)), token);
            Check(frames.Count == 5 && frames[4].GetProperty("method").ValueEquals("$/stream/cancel"));
            return null;

            async Task<string> CancelAsync()
            {
                using var source = CancellationTokenSource.CreateLinkedTokenSource(token);
                await using var stream = proxy.RangeAsync(2, source.Token).GetAsyncEnumerator(source.Token);
                var next = stream.MoveNextAsync().AsTask();
                var id = CallbackId(frames[^1]);
                source.Cancel();
                await ExpectOpeningCancellationAsync(next, token);
                Check(frames[^1].GetProperty("method").ValueEquals("$/cancelRequest"));
                return id;
            }
        }
    }

    [Test]
    [Arguments(1)]
    [Arguments(195)]
    public async Task CancellationInTheWriterProtectsTheStreamIdUntilTheFrameIsSent(int idLength)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var gateway = new JsonRpcBridgeDispatcher(new JsonRpcBridgeOptions
        {
            MaxJsonPayloadBytes = 256,
            MaxPendingCallbacks = 2
        });
        gateway.RegisterPeerContract<IJsonGateway>(identity => identity.HasScope("read"));
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var frames = new List<JsonElement>();
        var identity = new SharpLinkAuthenticationContext("device", "fleet", ["read"]);
        var session = new JsonRpcBridgeDispatcher.Session(gateway, "flushing", identity, send: (message, token) =>
        {
            frames.Add(Parse(message));
            return frames.Count == 4 ? new ValueTask(resume.Task.WaitAsync(token)) : ValueTask.CompletedTask;
        });
        await session.RunAsync(DriveAsync, guard.Token);

        async ValueTask<byte[]?> DriveAsync(CancellationToken token)
        {
            var proxy = (await ConnectedAsync(gateway, token)).GetProxy<IJsonGateway>();
            using var source = CancellationTokenSource.CreateLinkedTokenSource(token);
            await using var first = proxy.RangeAsync(2, source.Token).GetAsyncEnumerator(source.Token);
            var opening = first.MoveNextAsync().AsTask();
            source.Cancel();
            await ExpectOpeningCancellationAsync(opening, token);
            Check(frames.Count == 2 && frames[1].GetProperty("method").ValueEquals("$/cancelRequest"));

            await using var second = proxy.RangeAsync(2, token).GetAsyncEnumerator(token);
            var other = second.MoveNextAsync().AsTask();
            var streamId = new string('r', idLength);
            var pending = session.DispatchAsync(Ack(frames[0]), token).AsTask();
            try
            {
                // The longer ACK fits in 256 bytes even though its control envelope does not.
                Check(!pending.IsCompleted && frames.Count == 4);
                Check(frames[3].GetProperty("method").ValueEquals("$/stream/cancel"));
                Check(frames[3].GetProperty("params").GetProperty("streamId").ValueEquals(streamId));
                Check(await session.DispatchAsync(Ack(frames[2]), token) is null);
                await PeerFailureAsync(other, SharpLinkErrorCode.ProtocolViolation, token);
            }
            finally { resume.TrySetResult(); }
            Check(await pending.WaitAsync(token) is null);
            return null;

            byte[] Ack(JsonElement request)
            {
                var id = CallbackId(request);
                var utf8 = Encoding.UTF8.GetBytes($$$"""
                    {"jsonrpc":"2.0","id":"{{{id}}}","result":{"streamId":"{{{streamId}}}"}}
                    """);
                Check(utf8.Length <= 256);
                return utf8;
            }
        }
    }

    private static async Task<string> CancelOpeningAsync(ClientWebSocket socket, IJsonGateway proxy, CancellationToken ct)
    {
        using var source = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await using var stream = proxy.RangeAsync(2, source.Token).GetAsyncEnumerator(source.Token);
        var first = stream.MoveNextAsync().AsTask();
        var id = CallbackId(await ReceiveAsync(socket, ct));
        source.Cancel();
        var cancel = await ReceiveAsync(socket, ct);
        Check(cancel.GetProperty("method").ValueEquals("$/cancelRequest") &&
            cancel.GetProperty("params").GetProperty("id").ValueEquals(id));
        await ExpectOpeningCancellationAsync(first, ct);
        return id;
    }

    private static async Task ExpectOpeningCancellationAsync(Task first, CancellationToken ct)
    {
        try { await first.WaitAsync(ct); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return; }
        throw new InvalidOperationException("Expected the stream opening to be cancelled.");
    }
}
