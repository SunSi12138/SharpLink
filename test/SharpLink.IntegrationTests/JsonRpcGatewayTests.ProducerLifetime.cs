using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using SharpLink.Interop.JsonRpc;

namespace SharpLink.IntegrationTests;

public sealed partial class JsonRpcGatewayTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task V5ReverseUploadsStartIndependentlyWhenTheFirstMoveBlocks(bool stopFirst)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        await using var gateway = PeerGateway();
        gateway.RegisterPeerContract<IJsonFlow>(static _ => true);
        await using var app = await StartPeerHostAsync(gateway, ct);
        using var socket = CreateSocket();
        await socket.ConnectAsync(PeerAddress(app), ct);
        await NegotiateOutputAsync(socket, ct);
        var peer = await ConnectedAsync(gateway, ct);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var total = peer.GetProxy<IJsonFlow>().Total(Input(true), Input(false), ct).AsTask();
        var request = await ReceiveAsync(socket, ct);
        var id = CallbackId(request);
        var streams = request.GetProperty("_meta").GetProperty("streams");
        Check(streams.GetProperty("call").ValueEquals("l:1"));
        Check(streams.GetProperty("inputs").EnumerateArray().Select(slot => slot.GetString()).SequenceEqual(["x", "y"]));
        try
        {
            await SendAsync(socket, """
                {"jsonrpc":"2.0","method":"$/stream/accepted","params":{"call":"l:1","inputCredit":{"x":1,"y":1}}}
                """, ct);
            await CheckUploadAsync("y", 25);
            if (stopFirst)
            {
                await SendAsync(socket, """
                    {"jsonrpc":"2.0","method":"$/stream/stop","params":{"call":"l:1","slot":"x"}}
                    """, ct);
            }
            else
            {
                release.Set();
                await CheckUploadAsync("x", 17);
            }
            await exited.Task.WaitAsync(ct);
        }
        finally { release.Set(); }
        await ReplyAsync(socket, id, stopFirst ? "25" : "42", ct);
        Check(await total.WaitAsync(ct) == (stopFirst ? 25 : 42));
        await peer.InitiateGoAwayAsync(cancellationToken: ct);
        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, ct);

        async IAsyncEnumerable<int> Input(bool first, [EnumeratorCancellation] CancellationToken token = default)
        {
            if (first)
            {
                entered.SetResult();
                try
                {
                    // MoveNext must not prevent the other input from reaching the wire.
                    release.Wait(token);
                    yield return 17;
                }
                finally { exited.SetResult(); }
            }
            else
            {
                await entered.Task.WaitAsync(token);
                yield return 25;
            }
        }

        async Task CheckUploadAsync(string slot, int value)
        {
            var item = await ReceiveAsync(socket, ct);
            Check(item.GetProperty("method").ValueEquals("$/stream/item") && !item.TryGetProperty("id", out _));
            var data = item.GetProperty("params");
            Check(data.GetProperty("call").ValueEquals("l:1") && data.GetProperty("slot").ValueEquals(slot));
            Check(data.GetProperty("seq").GetInt32() == 0 && data.GetProperty("data").GetInt32() == value);
            var end = await ReceiveAsync(socket, ct);
            Check(end.GetProperty("method").ValueEquals("$/stream/complete") && !end.TryGetProperty("id", out _));
            var completion = end.GetProperty("params");
            Check(completion.GetProperty("call").ValueEquals("l:1") && completion.GetProperty("slot").ValueEquals(slot));
            Check(completion.GetProperty("count").GetInt32() == 1);
        }
    }

    [Test]
    public async Task ReverseUploadStopsAtTheCommittedItemWhenCreditAndStopArriveDuringFlush()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var gateway = PeerGateway();
        gateway.RegisterPeerContract<IJsonFlow>(static _ => true);
        var identity = new SharpLinkAuthenticationContext("device", "fleet", ["read"]);
        var flushing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var frames = new List<JsonElement>();
        var moves = 0;
        var session = new JsonRpcBridgeDispatcher.Session(gateway, "stop-during-flush", identity, send: (message, token) =>
        {
            frames.Add(Parse(message));
            if (frames.Count != 2) return ValueTask.CompletedTask;
            flushing.SetResult();
            return new ValueTask(resume.Task.WaitAsync(token));
        });
        await session.RunAsync(DriveAsync, guard.Token);
        Check(frames.Count == 2 && moves == 1 && session.BufferedStreamBytes == 0);

        async IAsyncEnumerable<int> Input()
        {
            await Task.Yield();
            try
            {
                moves++;
                yield return 42;
                // Deliberately ignore the token so an extra pull is observable.
                moves++;
                yield return 43;
            }
            finally { disposed.SetResult(); }
        }

        async ValueTask<byte[]?> DriveAsync(CancellationToken token)
        {
            await NegotiateOutputAsync(session, token);
            var peer = await ConnectedAsync(gateway, token);
            var first = peer.GetProxy<IJsonFlow>().First(Input(), token).AsTask();
            var id = CallbackId(frames.Single());
            try
            {
                await ControlAsync("""
                    {"jsonrpc":"2.0","method":"$/stream/accepted","params":{"call":"l:1","inputCredit":{"x":1}}}
                    """);
                await flushing.Task.WaitAsync(token);
                Check(frames[1].GetProperty("method").ValueEquals("$/stream/item"));
                var item = frames[1].GetProperty("params");
                Check(item.GetProperty("seq").GetInt32() == 0 && item.GetProperty("data").GetInt32() == 42);
                await ControlAsync("""
                    {"jsonrpc":"2.0","method":"$/stream/credit","params":{"call":"l:1","slot":"x","credit":1}}
                    """);
                await ControlAsync("""
                    {"jsonrpc":"2.0","method":"$/stream/stop","params":{"call":"l:1","slot":"x"}}
                    """);
                Check(!disposed.Task.IsCompleted);
            }
            finally { resume.TrySetResult(); }
            await disposed.Task.WaitAsync(token);
            await ControlAsync($$$"""{"jsonrpc":"2.0","id":"{{{id}}}","result":42}""");
            Check(await first.WaitAsync(token) == 42);
            return null;

            async Task ControlAsync(string json)
                => Check(await session.DispatchAsync(Encoding.UTF8.GetBytes(json), token) is null);
        }
    }

    public enum UploadEnd { CallerCancellation, RemoteStop, RemoteError }

    [Test]
    [Arguments(UploadEnd.CallerCancellation)]
    [Arguments(UploadEnd.RemoteStop)]
    [Arguments(UploadEnd.RemoteError)]
    public async Task V5ReverseUploadRetainsBothReservationsAndDrainUntilTheProducerExits(UploadEnd end)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        await using var gateway = new JsonRpcBridgeDispatcher(new JsonRpcBridgeOptions
        {
            Authenticator = SharpLinkAuthenticator.CreateServer((_, _) => ValueTask.FromResult(
                SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("device", "fleet", ["read"])))),
            MaxPendingCallbacks = 2,
            MaxActiveStreams = 1,
            StreamWindow = 1
        });
        gateway.RegisterPeerContract<IJsonFlow>(static _ => true);
        gateway.RegisterPeerContract<IJsonGateway>(static _ => true);
        await using var app = await StartPeerHostAsync(gateway, ct);
        using var socket = CreateSocket();
        await socket.ConnectAsync(PeerAddress(app), ct);
        await NegotiateOutputAsync(socket, ct);
        var peer = await ConnectedAsync(gateway, ct);
        var flow = peer.GetProxy<IJsonFlow>();
        var unary = peer.GetProxy<IJsonGateway>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resumeCallback = new ManualResetEventSlim();
        var callbackReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var source = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task drain;
        try
        {
            var first = flow.First(HeldInput(), source.Token).AsTask();
            var request = await ReceiveAsync(socket, ct);
            var id = CallbackId(request);
            Check(request.GetProperty("_meta").GetProperty("streams").GetProperty("call").ValueEquals("l:1"));
            await SendAsync(socket, """
                {"jsonrpc":"2.0","method":"$/stream/accepted","params":{"call":"l:1","inputCredit":{"x":1}}}
                """, ct);
            await entered.Task.WaitAsync(ct);
            if (end == UploadEnd.RemoteStop)
            {
                await SendAsync(socket, """
                    {"jsonrpc":"2.0","method":"$/stream/stop","params":{"call":"l:1","slot":"x"}}
                    """, ct);
                await cancelled.Task.WaitAsync(ct);
                await ReplyAsync(socket, id, "42", ct);
                Check(await first.WaitAsync(ct) == 42);
            }
            else if (end == UploadEnd.RemoteError)
            {
                // No slot stop or caller cancellation. The terminal alone must stop the upload.
                await SendAsync(socket, $$$"""
                    {"jsonrpc":"2.0","id":"{{{id}}}","error":{"code":-32003,"message":"offline"}}
                    """, ct);
                await PeerFailureAsync(first, SharpLinkErrorCode.Unavailable, ct);
            }
            else
            {
                source.Cancel();
                await ExpectOpeningCancellationAsync(first, ct);
                new ReverseOutput(id, "l:1").CheckCancel(await ReceiveAsync(socket, ct));
            }

            await cancelled.Task.WaitAsync(ct);
            Check(!exited.Task.IsCompleted);
            // One callback remains available, but the stream slot is occupied.
            await PeerFailureAsync(flow.First(HeldInput(), ct).AsTask(), SharpLinkErrorCode.ResourceExhausted, ct);
            var second = unary.WaitAsync(ct).AsTask();
            var secondId = CallbackId(await ReceiveAsync(socket, ct));
            await PeerFailureAsync(unary.WaitAsync(ct).AsTask(), SharpLinkErrorCode.ResourceExhausted, ct);
            await ReplyAsync(socket, secondId, "43", ct);
            Check(await second.WaitAsync(ct) == 43);
            resumeCallback.Set();
            await callbackReturned.Task.WaitAsync(ct);
            drain = peer.InitiateGoAwayAsync(cancellationToken: ct).AsTask();
            Check(peer.State == PeerSessionState.Draining && !drain.IsCompleted);
        }
        finally
        {
            resumeCallback.Set();
            release.TrySetResult();
        }
        await drain.WaitAsync(ct);
        Check(exited.Task.IsCompletedSuccessfully);
        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, ct);

        async IAsyncEnumerable<int> HeldInput([EnumeratorCancellation] CancellationToken token = default)
        {
            using var registration = token.Register(() =>
            {
                cancelled.TrySetResult();
                // A slow application callback must not delay the reply or the next unary.
                resumeCallback.Wait(ct);
                callbackReturned.TrySetResult();
            });
            entered.TrySetResult();
            try
            {
                // Observe cancellation, but deliberately keep MoveNextAsync suspended.
                await release.Task.WaitAsync(ct);
                yield return 7;
            }
            finally { exited.TrySetResult(); }
        }
    }
}
