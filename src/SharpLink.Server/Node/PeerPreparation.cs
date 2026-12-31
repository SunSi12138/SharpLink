namespace SharpLink;

public sealed partial class SharpLinkNode
{
    // The application owns each logical proxy. Supervising reconnect must
    // never pin a discarded proxy or its collectible generated assembly.
    private readonly List<WeakReference<PeerChannel>> _watchers = [];

    private TaskCompletionSource? _connectionChanges;

    internal Task ConnectionChanges(RpcTarget? target)
    {
        lock (_gate)
        {
            if (_state != NodeState.Running || target?.Removed != null) throw PeerSession.Unavailable();
            return (_connectionChanges ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }
    }

    private void SignalConnectionChanges()
    {
        _connectionChanges?.TrySetResult();
        _connectionChanges = null;
    }

    internal void Watch(PeerChannel channel)
    {
        lock (_gate)
        {
            _watchers.RemoveAll(reference => !reference.TryGetTarget(out _));
            _watchers.Add(new(channel));
        }
    }

    internal void SessionsChanged()
    {
        lock (_gate)
        {
            SignalConnectionChanges();
            if (_state != NodeState.Running) return;
            for (int i = _watchers.Count - 1; i >= 0; --i)
            {
                if (_watchers[i].TryGetTarget(out var channel)) channel.Refresh();
                else _watchers.RemoveAt(i);
            }
        }
    }
}

internal sealed partial class PeerChannel
{
    private int _watching, _refreshPending;

    private bool Qualifies(BoundRoutes[] routes) => routes.Length != 0 &&
        (_target == null || _target.Current.MeetsMinimum(routes.Select(route => route.Session)));

    internal void Refresh()
    {
        if (Interlocked.Increment(ref _refreshPending) == 1) _ = Task.Run(RefreshAsync);
    }

    private async Task RefreshAsync()
    {
        while (true)
        {
            Interlocked.Exchange(ref _refreshPending, 1);
            try { await PrepareAsync(Node.Limits.HandshakeTimeout).ConfigureAwait(false); }
            catch (Exception error)
            {
                // The prior cohort stays eligible only while it continues
                // to meet the current session and endpoint requirements.
                System.Diagnostics.Trace.TraceInformation("Background preparation failed: {0}", error.GetType().Name);
            }
            if (Interlocked.Decrement(ref _refreshPending) == 0) return;
        }
    }
}
