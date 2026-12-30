namespace SharpLink.IntegrationTests;

// The receive and heartbeat loops use this clock too. Only the thread entering
// MoveNextAsync may consume the probe, and only before it returns the ValueTask.
internal sealed class StreamStartTimeProvider : TimeProvider
{
    private sealed record Probe(Thread Owner, Action Callback);
    private Probe? _probe;

    internal ValueTask<bool> FirstMove(IAsyncEnumerator<int> reader, Action onTimestamp)
    {
        Volatile.Write(ref _probe, new Probe(Thread.CurrentThread, onTimestamp));
        try
        {
            var move = reader.MoveNextAsync();
            if (Volatile.Read(ref _probe) is not null)
                throw new InvalidOperationException("Stream startup did not read the clock synchronously.");
            return move;
        }
        finally
        {
            Volatile.Write(ref _probe, null);
        }
    }

    public override long GetTimestamp()
    {
        if (Volatile.Read(ref _probe) is { } probe && probe.Owner == Thread.CurrentThread)
        {
            Volatile.Write(ref _probe, null);
            probe.Callback();
        }
        return base.GetTimestamp();
    }
}
