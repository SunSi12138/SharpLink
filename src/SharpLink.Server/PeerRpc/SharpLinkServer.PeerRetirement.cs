namespace SharpLink.Server;

internal sealed partial class ServerConnectionState
{
    // This is the reverse service host on the dialer. The forward client has
    // already stopped selecting the physical connection. Keep both read loops
    // running so streams, cancels and responses can finish in the meantime.
    internal async Task DrainReverseServerAsync(CancellationToken ct)
    {
        var transport = Session.ReverseTransport!;
        MarkDraining();
        if (!transport.GoAwayReceived.IsCompleted)
            await Session.SendGoAwayAsync(LastAcceptedRequestId, SharpLinkErrorCode.Unavailable,
                "Peer connection is retiring.", ct).ConfigureAwait(false);

        // Local handler completion alone does not establish that the listener
        // consumed its replies. Wait for both the send fence and its GoAway.
        await _callsDrained.Task.WaitAsync(ct).ConfigureAwait(false);
        await Session.FlushSendQueueAsync(ct).ConfigureAwait(false);
        await transport.GoAwayReceived.WaitAsync(ct).ConfigureAwait(false);
    }
}

internal sealed partial class SharpLinkServer
{
    private static async Task RespondToPeerRetirementAsync(
        ReversePeerTransport transport, IPeerSession peer, CancellationToken ct)
    {
        try
        {
            await transport.GoAwayReceived.WaitAsync(ct).ConfigureAwait(false);
            // The listener's ordinary GoAway path seals reverse admission and
            // waits for pending responses before signaling the physical dialer.
            await peer.InitiateGoAwayAsync(cancellationToken: ct).ConfigureAwait(false);
        }
        catch (Exception) when (ct.IsCancellationRequested) { }
        catch (Exception error)
        {
            transport.Physical.NotifyDisconnected(error);
        }
    }
}
