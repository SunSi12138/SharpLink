using System.Reflection;

namespace SharpLink.IntegrationTests;

// Capture all four endpoints once. Looking them up again after cancellation
// could mistake a fresh connection with empty counters for successful cleanup.
internal sealed record PeerFlowPair(PeerFlowDirection Forward, PeerFlowDirection Reverse)
{
    internal static async Task<PeerFlowPair> CaptureAsync(
        ISharpLinkClient client, IPeerSession peer, CancellationToken ct)
    {
        var dialer = ((SharpLinkClient)client).GetVersionConnections().Single();
        if (!dialer.TryGetConnection(out var physical))
            throw new InvalidOperationException("No connected dialer.");
        var transport = physical.Session.PeerTransport ?? throw new InvalidOperationException("Peer not negotiated.");
        var drain = await Retirement(transport).Task.WaitAsync(ct);
        var worker = (ServerConnectionState)drain.Target!;

        var attachment = peer.GetType().GetField("_attachment", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(peer) ?? throw new InvalidOperationException("Peer already detached.");
        var hub = (ServerConnectionState)attachment.GetType().GetProperty("Connection")!.GetValue(attachment)!;
        var reverse = (SharpLinkClient)attachment.GetType().GetProperty("Client")!.GetValue(attachment)!;
        if (!reverse.GetVersionConnections().Single().TryGetConnection(out var callback) ||
            !ReferenceEquals(callback.Session.ReverseTransport?.Physical, hub.Session) ||
            !ReferenceEquals(worker.Session.ReverseTransport?.Physical, physical.Session))
            throw new InvalidOperationException("Wrong physical owner for a reverse session.");
        return new(new(physical, hub), new(callback, worker));
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_drainServer")]
    private static extern ref TaskCompletionSource<Func<CancellationToken, Task>> Retirement(ReversePeerTransport owner);
}

internal sealed class PeerFlowDirection(ClientConnection client, ServerConnectionState server)
{
    internal ClientConnection Client => client;
    internal ServerConnectionState Server => server;
    internal StreamFlowController ClientFlow { get; } = Protocol(client.Session).FlowController!;
    internal StreamFlowController ServerFlow { get; } = Protocol(server.Session).FlowController!;

    internal bool Clean =>
        client.ActiveCallCount == 0 && client.PendingCalls.Count == 0 &&
        client.CallAdmissionReservationCount == 0 && server.ActiveCalls == 0 &&
        server.CallCancellations.Count == 0 && server.PreparedBindings.Snapshot().Users == 0 &&
        Whole(client.Session, ClientFlow) && Whole(server.Session, ServerFlow);

    private static bool Whole(RpcSession session, StreamFlowController flow)
        => session.IsConnected && ReferenceEquals(Protocol(session).FlowController, flow) &&
           session.QueuedSendBytes == 0 && session.StreamManager.ActiveStreamCount == 0 &&
           session.PreCreditSerializedBytes == 0 && session.PreCreditSerializedWaiterCount == 0 &&
           flow.RetainedSendStreamCount == 0 && flow.RetainedReceiveStreamCount == 0 &&
           flow.PendingSendCreditWaiterCount == 0 && session.NegotiatedOptions is { } options &&
           flow.SendConnectionCredit == options.ConnectionReceiveWindowBytes &&
           Volatile.Read(ref ReceiveCredit(flow)) == options.ConnectionReceiveWindowBytes;

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_protocolState")]
    private static extern ref RpcSessionProtocolState Protocol(RpcSession owner);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_receiveConnectionCredit")]
    private static extern ref long ReceiveCredit(StreamFlowController owner);
}
