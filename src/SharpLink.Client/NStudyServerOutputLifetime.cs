namespace SharpLink.Client;

// The enumeration can report a deadline before the runtime dispatcher has
// physically left its decoder/cleanup. Dynamic output also shares its module lease.
internal class NStudyServerOutputLifetime : ClientRpcPhysicalLifetime
{
    private readonly Lock _gate = new();
    private bool _consumerClosed;
    private bool _dispatcherClaimed;
    private Func<ValueTask>? _closeDispatcher;

    internal NStudyServerOutputLifetime() : this(hasModuleLease: false) { }

    protected NStudyServerOutputLifetime(bool hasModuleLease) : base(hasModuleLease) { }

    protected override void ReleaseOwnedResources() { }

    // The enclosing enumerator still holds its consumer reference when
    // transferring local iterator cleanup to the background.
    internal NStudyServerOutputLifetime? RetainModuleForIteratorDrain()
    {
        if (!HasModuleLease)
            return null;
        if (!TryRetain())
            throw new InvalidOperationException("The output lifetime has already drained.");
        return this;
    }

    internal void ClaimDispatcher()
    {
        lock (_gate)
        {
            if (_consumerClosed)
                throw new OperationCanceledException("The prepared output consumer has already exited.");
            if (_dispatcherClaimed)
                throw new InvalidOperationException("The prepared output already owns a dispatcher.");
            if (!TryRetain())
                throw new InvalidOperationException("The output lifetime has already drained.");
            _dispatcherClaimed = true;
        }
    }

    internal void AttachDispatcher(Func<ValueTask> close)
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
        Func<ValueTask>? close;
        lock (_gate)
        {
            if (_consumerClosed)
                return;
            _consumerClosed = true;
            close = _closeDispatcher;
            _closeDispatcher = null;
        }
        if (close is not null)
            _ = ObserveLateCloseAsync(close);
        Dispose();
    }

    private static async Task ObserveLateCloseAsync(Func<ValueTask> close)
    {
        // Normal disposal is awaited by the consumer. Only an abandoned
        // dispatcher remains for this fallback to finish and observe.
        try { await close().ConfigureAwait(false); }
        catch { }
    }
}

internal sealed class NStudyModuleOutputLifetime(
    SharpLinkDynamicModuleLease lease, CancellationTokenSource? linked,
    SharpLinkClientStreamModuleLeaseOwner? input) : NStudyServerOutputLifetime(lease.IsAcquired)
{
    private ClientRpcModuleResources _resources = new(lease, linked, input);

    protected override void ReleaseOwnedResources() => _resources.Release();
}
