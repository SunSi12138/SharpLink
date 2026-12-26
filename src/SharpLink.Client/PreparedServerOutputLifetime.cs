namespace SharpLink.Client;

// The enumeration can report a deadline before the runtime dispatcher has
// physically left its decoder/cleanup. Both share the one original module lease.
internal sealed class PreparedServerOutputLifetime(
    SharpLinkDynamicModuleLease lease, CancellationTokenSource? linked) : IDisposable
{
    private readonly Lock _gate = new();
    private int _owners = 1;
    private bool _consumerClosed;
    private bool _dispatcherClaimed;
    private StreamPhysicalLease _closeDispatcher;

    internal void RetainTypedExecution()
    {
        lock (_gate)
        {
            if (_consumerClosed)
                throw new OperationCanceledException("The prepared output consumer has already exited.");
            _owners++;
        }
    }

    internal void ClaimDispatcher()
    {
        lock (_gate)
        {
            if (_consumerClosed)
                throw new OperationCanceledException("The prepared output consumer has already exited.");
            if (_dispatcherClaimed)
                throw new InvalidOperationException("The prepared output already owns a dispatcher.");
            _dispatcherClaimed = true;
            _owners++;
        }
    }

    internal void AttachDispatcher(StreamPhysicalLease close)
    {
        lock (_gate)
        {
            if (!_consumerClosed)
            {
                _closeDispatcher = close;
                return;
            }
        }
        _ = ObserveLateCloseAsync(close);
    }

    internal void CloseConsumer()
    {
        StreamPhysicalLease close;
        lock (_gate)
        {
            if (_consumerClosed)
                return;
            _consumerClosed = true;
            close = _closeDispatcher;
            _closeDispatcher = default;
        }
        if (close.IsPresent)
            _ = ObserveLateCloseAsync(close);
        Dispose();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (--_owners != 0)
                return;
        }
        try { linked?.Dispose(); }
        finally { lease.Dispose(); }
    }

    private static async Task ObserveLateCloseAsync(StreamPhysicalLease close)
    {
        // Normal disposal is awaited by the consumer. Only an abandoned
        // dispatcher remains for this fallback to finish and observe.
        try { await close.CloseAsync().ConfigureAwait(false); }
        catch { }
    }
}
