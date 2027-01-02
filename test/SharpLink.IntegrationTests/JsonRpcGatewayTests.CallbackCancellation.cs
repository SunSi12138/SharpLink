using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using SharpLink.Interop.JsonRpc;

namespace SharpLink.IntegrationTests;

public sealed partial class JsonRpcGatewayTests
{
    [Test]
    public async Task CancelledOpeningIgnoresLateAcceptanceAndReleasesItsSlotExactlyOnce()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        await using var gateway = PeerGateway();
        gateway.RegisterPeerContract<IJsonGateway>(identity => identity.HasScope("read"));
        await using var app = await StartPeerHostAsync(gateway, ct);
        using var socket = CreateSocket();
        await socket.ConnectAsync(PeerAddress(app), ct);
        await NegotiateOutputAsync(socket, ct);
        var proxy = (await ConnectedAsync(gateway, ct)).GetProxy<IJsonGateway>();
        var cancelled = await CancelOpeningAsync(socket, proxy, ct, checkQuota: true);

        // The sender already knows the call ordinal. It can retire the opening and
        // reuse its only callback slot without waiting for the peer's acceptance.
        var unary = proxy.AddAsync(20, 22).AsTask();
        var request = await ReceiveAsync(socket, ct);
        Check(request.GetProperty("method").ValueEquals("IJsonGateway.AddAsync"));
        await ReplyAsync(socket, CallbackId(request), "42", ct);
        Check(await unary.WaitAsync(ct) == 42);

        await SendAsync(socket, "[" + cancelled.Accepted + "," + cancelled.Item(0, "7") + "]", ct);
        await SendAsync(socket, cancelled.Finish(1), ct);
        await SendAsync(socket, cancelled.Accepted, ct);
        await SendAsync(socket, new ReverseOutput("s:unknown", "l:9999").Accepted, ct);
        await SendAsync(socket, Add, ct);
        // No unsolicited cancellation or duplicate terminal can precede the barrier.
        Check(Error(await ReceiveAsync(socket, ct)) == -32601);

        var rejected = await CancelOpeningAsync(socket, proxy, ct, checkQuota: true);
        Check(rejected.Id != cancelled.Id && rejected.Call != cancelled.Call);
        await SendAsync(socket, $$$"""
            {"jsonrpc":"2.0","id":"{{{rejected.Id}}}","error":{"code":-32001,"message":"cancelled"}}
            """, ct);
        await SendAsync(socket, rejected.Accepted, ct);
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
        await NegotiateOutputAsync(socket, ct);
        var proxy = (await ConnectedAsync(gateway, ct)).GetProxy<IJsonGateway>();
        await using var active = proxy.RangeAsync(1, ct).GetAsyncEnumerator(ct);
        var next = active.MoveNextAsync().AsTask();
        var output = ReadReverseOutput(await ReceiveAsync(socket, ct));
        await SendAsync(socket, output.Accepted, ct);
        var cancelled = await CancelOpeningAsync(socket, proxy, ct);
        Check(output.Call == "l:1" && cancelled.Call == "l:2" && output.Id != cancelled.Id);
        await SendAsync(socket, cancelled.Accepted, ct);
        await SendAsync(socket, cancelled.Item(0, "100"), ct);
        // Even a forged result naming the active call belongs to the cancelled request ID.
        await SendAsync(socket, new ReverseOutput(cancelled.Id, output.Call).Result(0), ct);
        await SendAsync(socket, output.Item(0, "42"), ct);
        Check(await next.WaitAsync(ct) && active.Current == 42);
        await SendAsync(socket, output.Finish(1), ct);
        await SendAsync(socket, Add, ct);
        Check(Error(await ReceiveAsync(socket, ct)) == -32601);
        Check(!await active.MoveNextAsync());
        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, ct);
    }

    [Test]
    public async Task AcceptanceWhileCancellationWaitsForTheWriterUsesOnlyTheOriginalRequestId()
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
        Check(frames.Count == 3 && session.BufferedStreamBytes == 0);
        ReadReverseOutput(frames[0]).CheckCancel(frames[2]);

        async ValueTask<byte[]?> DriveAsync(CancellationToken token)
        {
            await NegotiateOutputAsync(session, token);
            using var source = CancellationTokenSource.CreateLinkedTokenSource(token);
            var proxy = (await ConnectedAsync(gateway, token)).GetProxy<IJsonGateway>();
            await using var stream = proxy.RangeAsync(2, source.Token).GetAsyncEnumerator(source.Token);
            var first = stream.MoveNextAsync().AsTask();
            var output = ReadReverseOutput(frames.Single());
            var blocked = session.SendAsync("{}"u8.ToArray(), token).AsTask();
            try
            {
                source.Cancel();
                Check(!blocked.IsCompleted && !first.IsCompleted);
                var late = "[" + output.Accepted + "," + output.Item(0, "42") + "]";
                Check(await session.DispatchAsync(Encoding.UTF8.GetBytes(late), token) is null);
                Check(frames.Count == 2 && session.BufferedStreamBytes == 0);
            }
            finally { resume.TrySetResult(); }
            await blocked.WaitAsync(token);
            await ExpectOpeningCancellationAsync(first, token);
            Check(await session.DispatchAsync(Encoding.UTF8.GetBytes(output.Finish(1)), token) is null);
            return null;
        }
    }

    [Test]
    public async Task AbandonedOpeningsReleaseCapacityBeforeExpiryAndIgnoreExpiredReplies()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var lifetime = TimeSpan.FromSeconds(1);
        await using var gateway = new JsonRpcBridgeDispatcher(new JsonRpcBridgeOptions
        {
            RequestTimeout = lifetime,
            MaxPendingCallbacks = 1,
            MaxActiveStreams = 1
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
            await NegotiateOutputAsync(session, token);
            var proxy = (await ConnectedAsync(gateway, token)).GetProxy<IJsonGateway>();
            var first = await CancelAsync();
            var second = await CancelAsync();
            Check(frames.Count == 4 && first.Id != second.Id && first.Call == "l:1" && second.Call == "l:2");
            await Task.Delay(lifetime + TimeSpan.FromMilliseconds(100), token);
            var third = await CancelAsync();
            Check(frames.Count == 6 && third.Id != second.Id && third.Call == "l:3");
            foreach (var stale in new[] { first, second, third })
            {
                var batch = "[" + stale.Accepted + "," + stale.Item(0, "3") + ","
                    + stale.Complete(1) + "," + stale.Result(1) + "]";
                Check(await session.DispatchAsync(Encoding.UTF8.GetBytes(batch), token) is null);
                Check(frames.Count == 6 && session.BufferedStreamBytes == 0);
            }
            return null;

            async Task<ReverseOutput> CancelAsync()
            {
                using var source = CancellationTokenSource.CreateLinkedTokenSource(token);
                await using var stream = proxy.RangeAsync(2, source.Token).GetAsyncEnumerator(source.Token);
                var next = stream.MoveNextAsync().AsTask();
                var output = ReadReverseOutput(frames[^1]);
                source.Cancel();
                await ExpectOpeningCancellationAsync(next, token);
                output.CheckCancel(frames[^1]);
                return output;
            }
        }
    }

    [Test]
    [Arguments(1)]
    [Arguments(195)]
    public async Task CancellationInTheWriterCannotBeRedirectedByAPeerSuppliedCallName(int idLength)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var gateway = new JsonRpcBridgeDispatcher(new JsonRpcBridgeOptions
        {
            MaxJsonPayloadBytes = 256,
            MaxPendingCallbacks = 2,
            MaxActiveStreams = 2
        });
        gateway.RegisterPeerContract<IJsonGateway>(identity => identity.HasScope("read"));
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var frames = new List<JsonElement>();
        var identity = new SharpLinkAuthenticationContext("device", "fleet", ["read"]);
        var session = new JsonRpcBridgeDispatcher.Session(gateway, "flushing", identity, send: (message, token) =>
        {
            frames.Add(Parse(message));
            if (frames.Count != 3) return ValueTask.CompletedTask;
            cancelling.TrySetResult();
            return new ValueTask(resume.Task.WaitAsync(token));
        });
        await session.RunAsync(DriveAsync, guard.Token);

        async ValueTask<byte[]?> DriveAsync(CancellationToken token)
        {
            await NegotiateOutputAsync(session, token);
            var proxy = (await ConnectedAsync(gateway, token)).GetProxy<IJsonGateway>();
            using var source = CancellationTokenSource.CreateLinkedTokenSource(token);
            await using var first = proxy.RangeAsync(2, source.Token).GetAsyncEnumerator(source.Token);
            var opening = first.MoveNextAsync().AsTask();
            await using var second = proxy.RangeAsync(2, token).GetAsyncEnumerator(token);
            var other = second.MoveNextAsync().AsTask();
            var cancelled = ReadReverseOutput(frames[0]);
            var active = ReadReverseOutput(frames[1]);
            Check(cancelled.Call == "l:1" && active.Call == "l:2" && cancelled.Id != active.Id);
            source.Cancel();
            try
            {
                await cancelling.Task.WaitAsync(token);
                Check(frames.Count == 3 && !opening.IsCompleted && !other.IsCompleted);
                cancelled.CheckCancel(frames[2]);
                await using (var blocked = proxy.RangeAsync(2, token).GetAsyncEnumerator(token))
                    await PeerFailureAsync(blocked.MoveNextAsync().AsTask(), SharpLinkErrorCode.ResourceExhausted, token);

                // Both requests receive a forged result with the same peer-chosen name.
                // The large value fits in a 256-byte result but would not fit in a cancel notification.
                foreach (var output in new[] { cancelled, active })
                {
                    Check(await session.DispatchAsync(Encoding.UTF8.GetBytes(output.Accepted), token) is null);
                    Check(await session.DispatchAsync(Encoding.UTF8.GetBytes(output.Complete(0)), token) is null);
                    var forged = new ReverseOutput(output.Id, new string('r', idLength)).Result(0);
                    var utf8 = Encoding.UTF8.GetBytes(forged);
                    Check(utf8.Length <= 256 && (idLength == 1 || utf8.Length >= 250));
                    Check(await session.DispatchAsync(utf8, token) is null);
                }
                await PeerFailureAsync(other, SharpLinkErrorCode.ProtocolViolation, token);
                Check(frames.Count == 3 && !opening.IsCompleted);
            }
            finally { resume.TrySetResult(); }
            await ExpectOpeningCancellationAsync(opening, token);
            Check(frames.Count == 3 && session.BufferedStreamBytes == 0);
            return null;
        }
    }

    private static async Task<ReverseOutput> CancelOpeningAsync(ClientWebSocket socket, IJsonGateway proxy,
        CancellationToken ct, bool checkQuota = false)
    {
        using var source = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await using var stream = proxy.RangeAsync(2, source.Token).GetAsyncEnumerator(source.Token);
        var first = stream.MoveNextAsync().AsTask();
        var output = ReadReverseOutput(await ReceiveAsync(socket, ct));
        if (checkQuota)
        {
            await using var blocked = proxy.RangeAsync(1, ct).GetAsyncEnumerator(ct);
            await PeerFailureAsync(blocked.MoveNextAsync().AsTask(), SharpLinkErrorCode.ResourceExhausted, ct);
        }
        source.Cancel();
        output.CheckCancel(await ReceiveAsync(socket, ct));
        await ExpectOpeningCancellationAsync(first, ct);
        return output;
    }

    private static async Task ExpectOpeningCancellationAsync(Task first, CancellationToken ct)
    {
        try { await first.WaitAsync(ct); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return; }
        throw new InvalidOperationException("Expected the stream opening to be cancelled.");
    }
}
