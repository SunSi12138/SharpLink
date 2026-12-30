namespace SharpLink.Hosting;

internal sealed class SharpLinkClientAccessor : ISharpLinkClientAccessor
{
    private readonly Lock _gate = new();
    private readonly TaskCompletionSource<ISharpLinkClient> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private ISharpLinkClient? _client;
    private volatile bool _stopped;

    public ValueTask<ISharpLinkClient> GetClientAsync(CancellationToken cancellationToken = default)
    {
        if (_stopped)
            return ValueTask.FromException<ISharpLinkClient>(CreateUnavailableException());

        var client = Volatile.Read(ref _client);
        if (client is not null)
        {
            if (_stopped)
                return ValueTask.FromException<ISharpLinkClient>(CreateUnavailableException());
            return ValueTask.FromResult(client);
        }

        if (_stopped)
            return ValueTask.FromException<ISharpLinkClient>(CreateUnavailableException());
        var task = _ready.Task;
        return cancellationToken.CanBeCanceled
            ? new ValueTask<ISharpLinkClient>(task.WaitAsync(cancellationToken))
            : new ValueTask<ISharpLinkClient>(task);
    }

    public void SetClient(ISharpLinkClient client)
    {
        ArgumentNullException.ThrowIfNull(client);

        lock (_gate)
        {
            if (_stopped)
                throw CreateUnavailableException();
            if (_client is not null)
                throw new InvalidOperationException("SharpLink client has already been published.");
            _client = client;
        }

        _ready.TrySetResult(client);
    }

    public void Fail(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        lock (_gate)
        {
            _stopped = true;
            _client = null;
        }
        // The host owns the readiness signal even when nobody requested a client
        // or all waiters cancelled. Awaiting callers still receive the original error.
        if (_ready.TrySetException(exception))
            _ = _ready.Task.Exception;
    }

    public void Stop() => Fail(CreateUnavailableException());

    private static InvalidOperationException CreateUnavailableException()
        => new("SharpLink client is not available because the host has already stopped.");
}
