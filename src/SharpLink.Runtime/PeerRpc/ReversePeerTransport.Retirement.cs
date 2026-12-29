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

    // A GoAway can initiate retirement or acknowledge a local topology cut.
    // Commit the owner before publishing either signal to the cleanup worker.
    private const int LocalRetirement = 1, RemoteRetirement = 2;
    private int _retirementOwner;

    internal Task GoAwayReceived => _goAway.Task;
    internal void BeginLocalRetirement()
        => Interlocked.CompareExchange(ref _retirementOwner, LocalRetirement, 0);

    internal void NotifyGoAway()
    {
        Interlocked.CompareExchange(ref _retirementOwner, RemoteRetirement, 0);
        _goAway.TrySetResult();
    }

    internal void BindRetirement(Func<CancellationToken, Task> drainServer)
        => _drainServer.TrySetResult(drainServer);

    internal async Task DrainAsync(CancellationToken ct)
    {
        var drain = await _drainServer.Task.WaitAsync(ct).ConfigureAwait(false);
        await drain(ct).ConfigureAwait(false);
    }

    // Local topology changes bound both the handshake and the drain. For a
    // listener-initiated GoAway the listener enforces its own deadline by closing
    // the socket. Local shutdown still interrupts either kind of detached wait.
    internal async Task RetireAsync(CancellationToken shutdown)
    {
        using var grace = Volatile.Read(ref _retirementOwner) == RemoteRetirement
            ? null
            : new CancellationTokenSource(TimeSpan.FromSeconds(5), Physical.RuntimeContext.TimeProvider);
        using var stop = grace is null
            ? CancellationTokenSource.CreateLinkedTokenSource(shutdown, Physical.LifetimeToken)
            : CancellationTokenSource.CreateLinkedTokenSource(grace.Token, shutdown, Physical.LifetimeToken);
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
