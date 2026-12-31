using System.Net.WebSockets;
using SharpLink.Interop.JsonRpc;

namespace SharpLink.IntegrationTests;

public sealed partial class JsonRpcGatewayTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task V5ReverseUploadRetainsBothReservationsAndDrainUntilTheProducerExits(bool remoteStop)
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
            if (remoteStop)
            {
                await SendAsync(socket, """
                    {"jsonrpc":"2.0","method":"$/stream/stop","params":{"call":"l:1","slot":"x"}}
                    """, ct);
                await ReplyAsync(socket, id, "42", ct);
                Check(await first.WaitAsync(ct) == 42);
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
            drain = peer.InitiateGoAwayAsync(cancellationToken: ct).AsTask();
            Check(peer.State == PeerSessionState.Draining && !drain.IsCompleted);
        }
        finally { release.TrySetResult(); }
        await drain.WaitAsync(ct);
        Check(exited.Task.IsCompletedSuccessfully);
        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, ct);

        async IAsyncEnumerable<int> HeldInput([EnumeratorCancellation] CancellationToken token = default)
        {
            using var registration = token.Register(() => cancelled.TrySetResult());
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
