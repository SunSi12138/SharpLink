namespace SharpLink.Runtime;

internal sealed partial class RpcSession
{
    // The physical session owns PeerTransport. A logical session instead runs on
    // ReverseTransport. The two references are never set on the same RpcSession.
    internal ReversePeerTransport? PeerTransport => _peerTransport;
    internal ReversePeerTransport? ReverseTransport => _transport as ReversePeerTransport;
}

internal sealed partial class ReversePeerTransport
{
    private readonly TaskCompletionSource _goAway = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<Func<CancellationToken, Task>> _drainServer =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal Task GoAwayReceived => _goAway.Task;
    internal void NotifyGoAway() => _goAway.TrySetResult();
    internal void BindRetirement(Func<CancellationToken, Task> drainServer)
        => _drainServer.TrySetResult(drainServer);

    internal async Task DrainAsync(CancellationToken ct)
    {
        var drain = await _drainServer.Task.WaitAsync(ct).ConfigureAwait(false);
        await drain(ct).ConfigureAwait(false);
    }

    // An orderly topology change can race the reverse handshake. Include that wait
    // in the same finite grace period as the drain. Explicit stop and physical
    // failure bypass the grace, even after topology ownership has been detached.
    internal async Task RetireAsync(CancellationToken shutdown)
    {
        using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(5), Physical.RuntimeContext.TimeProvider);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(
            grace.Token, shutdown, Physical.LifetimeToken);
        try
        {
            await DrainAsync(stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception error) when (error is SharpLinkException or IOException or SocketException or ObjectDisposedException)
        {
            // Broken or already closed transports cannot deliver a drain fence.
            // The cleanup owner always proceeds with terminal disposal.
        }
    }
}
