using System.Net.WebSockets;
using PeerRpc;
using SharpLink.Interop.JsonRpc;

namespace SharpLink.IntegrationTests;

public sealed partial class JsonRpcGatewayTests
{
    [Test]
    [Arguments(0)]
    [Arguments(-32001)]
    [Arguments(-32007)]
    public async Task HandlerCanDrainItsOwnSocketBeforeReturningTheFinalReply(int expectedError)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        await using var gateway = PeerGateway();
        var hub = new DrainingHub(gateway.Peers);
        gateway.RegisterService<IHub>(hub);
        gateway.RegisterPeerContract<ISensor>(identity => identity.HasScope("read"));
        await using var app = await StartPeerHostAsync(gateway, ct);
        using var socket = CreateSocket();
        await socket.ConnectAsync(PeerAddress(app), ct);
        var peer = await ConnectedAsync(gateway, ct);
        using var stopWaiting = new CancellationTokenSource();
        stopWaiting.Cancel();
        await ExpectCancelledAsync(peer.InitiateGoAwayAsync(cancellationToken: stopWaiting.Token));
        Check(peer.State == PeerSessionState.Active);

        await SendAsync(socket, """{"jsonrpc":"2.0","id":8,"method":"IHub.ReportAsync"}""", ct);
        Check(await hub.Started.Task.WaitAsync(ct) == peer);
        Check(gateway.Peers.ActiveSessionCount == 0 && peer.State == PeerSessionState.Draining);
        var external = peer.InitiateGoAwayAsync(cancellationToken: ct).AsTask();
        using var waiter = new CancellationTokenSource();
        var cancelled = peer.InitiateGoAwayAsync(cancellationToken: waiter.Token);
        waiter.Cancel();
        await ExpectCancelledAsync(cancelled);
        Check(!external.IsCompleted && peer.State == PeerSessionState.Draining);
        await SendAsync(socket, Add, ct);
        Check(Error(await ReceiveAsync(socket, ct)) == -32003);

        if (expectedError == -32001)
            await SendAsync(socket, Cancel, ct);
        else if (expectedError == -32007)
            hub.Release.SetException(new SharpLinkException(SharpLinkErrorCode.PermissionDenied, "private"));
        else
            hub.Release.SetResult("last reply");
        var final = await ReceiveAsync(socket, ct);
        Check(final.GetProperty("id").GetInt32() == 8);
        if (expectedError == 0) Check(final.GetProperty("result").ValueEquals("last reply"));
        else Check(Error(final) == expectedError && !final.GetRawText().Contains("private", StringComparison.Ordinal));
        await external.WaitAsync(ct);
        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, ct);
        await UntilAsync(() => peer.State == PeerSessionState.Closed, ct);

        static async Task ExpectCancelledAsync(ValueTask wait)
        {
            try { await wait; }
            catch (OperationCanceledException) { return; }
            throw new InvalidOperationException("Expected a cancelled drain waiter.");
        }
    }

    private sealed class DrainingHub(ISharpLinkPeerRegistry peers) : IHub
    {
        internal readonly TaskCompletionSource<IPeerSession> Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<string> Release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<string> ReportAsync(CancellationToken cancellationToken, SharpLinkCallContextValue call = default)
        {
            if (!peers.TryGetSessionById(call.SessionId!, out var peer) || peer is null)
                throw new InvalidOperationException("Missing caller.");
            await Task.Yield();
            await peer.InitiateGoAwayAsync(cancellationToken: cancellationToken);
            await peer.InitiateGoAwayAsync(cancellationToken: cancellationToken);
            Started.SetResult(peer);
            return await Release.Task.WaitAsync(cancellationToken);
        }
    }

    [Test]
    public async Task FailedCloseStopsTheReaderAndReachesTheExternalDrainWaiter()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        await using var gateway = PeerGateway();
        gateway.RegisterPeerContract<ISensor>(_ => true);
        var finish = new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var failure = new IOException("close failed");
        var session = new JsonRpcBridgeDispatcher.Session(gateway, "ws", new SharpLinkAuthenticationContext("device"),
            send: (_, _) => ValueTask.CompletedTask, closeOutput: _ => Task.FromException(failure));
        var reader = session.RunAsync(token => new ValueTask<byte[]?>(finish.Task.WaitAsync(token)), ct);
        var peer = await ConnectedAsync(gateway, ct);
        try
        {
            await peer.InitiateGoAwayAsync(cancellationToken: ct);
            throw new InvalidOperationException("Expected a close failure.");
        }
        catch (IOException error) when (ReferenceEquals(error, failure)) { }
        await reader.WaitAsync(ct);
        Check(peer.State == PeerSessionState.Closed && gateway.Peers.ActiveSessionCount == 0);
    }
}
