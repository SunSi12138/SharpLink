using System.Runtime.CompilerServices;

namespace SharpLink.Server;

internal sealed partial class ServerConnectionState
{
    // Only the physical listener needs a separate OneWay fence. A normal
    // response keeps the dialer's pending slot live. For OneWay the local
    // dispatch receipt, including queued admission, is the only completion.
    private int _peerOneWay;
    private TaskCompletionSource? _peerOneWayDrained;

    internal void BeginPeerOneWay() => Interlocked.Increment(ref _peerOneWay);

    internal void EndPeerOneWay()
    {
        if (Interlocked.Decrement(ref _peerOneWay) == 0)
            TrySignalPeerOneWayDrained();
    }

    internal void TrySignalPeerOneWayDrained()
    {
        // A zero observed before the drain may belong to an earlier idle
        // interval. Pair this fresh count with the published drain waiter.
        var drained = Volatile.Read(ref _peerOneWayDrained);
        if (drained is not null && Volatile.Read(ref _peerOneWay) == 0)
            drained.TrySetResult();
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    internal async ValueTask JoinPeerOneWayAsync(ValueTask dispatch)
    {
        try { await dispatch.ConfigureAwait(false); }
        finally { EndPeerOneWay(); }
    }

    internal Task WaitForPeerOneWayAsync(CancellationToken ct)
    {
        // MarkDraining has already sealed physical admission. Publish the
        // signal before rechecking the count to cover a concurrent release.
        if (Volatile.Read(ref _peerOneWay) == 0)
            return Task.CompletedTask;
        var drained = LazyInitializer.EnsureInitialized(ref _peerOneWayDrained,
            static () => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        return Volatile.Read(ref _peerOneWay) == 0 ? Task.CompletedTask : drained.Task.WaitAsync(ct);
    }

    // Stop and a failed manifest broadcast may both own a reference to this
    // connection. Commit one reason and deadline, even before a ListenerPeer
    // exists to coalesce concurrent drains. The loser only joins cleanup.
    private TaskCompletionSource? _listenerRetirement;

    internal async Task SendListenerGoAwayAsync(SharpLinkErrorCode reason, string? message, CancellationToken ct)
    {
        var retired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (Interlocked.CompareExchange(ref _listenerRetirement, retired, null) is { } existing)
        {
            await existing.Task.WaitAsync(ConnectionToken).ConfigureAwait(false);
            return;
        }

        try
        {
            MarkDraining();
            // The control lane may overtake ordinary frames. Older clients
            // still require their first negotiated manifest before GoAway.
            await WaitForBootstrapManifestAsync(ct).ConfigureAwait(false);
            var physicalPeer = Session.PeerTransport is not null;
            if (PeerSession is { } peer)
                await peer.InitiateGoAwayAsync(reason, message, ct).ConfigureAwait(false);
            else
            {
                // The reverse handshake can still be running while the
                // listener already owns accepted forward notifications.
                if (physicalPeer)
                    await WaitForPeerOneWayAsync(ct).ConfigureAwait(false);
                await Session.SendGoAwayAsync(LastAcceptedRequestId, reason, message ?? "Server is draining.", ct)
                    .ConfigureAwait(false);
            }
        }
        finally
        {
            retired.TrySetResult();
        }
    }

    // A reverse GoAway can interrupt a pending Bind before a ListenerPeer
    // exists. Join the same reply fence as Stop, then leave the socket to
    // the dialer until it consumes its outstanding forward responses.
    internal async Task DrainUnpublishedPeerAsync(CancellationToken ct)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, ConnectionToken);
        await SendListenerGoAwayAsync(SharpLinkErrorCode.Unavailable, null, lifetime.Token).ConfigureAwait(false);
        await Task.Delay(Timeout.InfiniteTimeSpan, lifetime.Token).ConfigureAwait(false);
    }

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
