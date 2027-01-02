namespace SharpLink;

// One circuit for all workers of a dialer in this snapshot. Results from an
// earlier closed period cannot close the circuit behind the half-open probe.
internal sealed class TargetDialCircuit(NodeTargetOptions options, TimeProvider clock)
{
    private readonly Lock _gate = new();
    private int _failures;
    private long _generation, _openedAt;
    private TaskCompletionSource? _probe;

    internal async ValueTask<long> EnterAsync(CancellationToken token)
    {
        while (true)
        {
            Task wait;
            lock (_gate)
            {
                if (_failures < options.DialFailureThreshold) return _generation;
                using var reading = new RetryDeadline.ClockRead();
                var remaining = options.CircuitOpenDuration - clock.GetElapsedTime(_openedAt);
                if (remaining > TimeSpan.Zero) wait = Task.Delay(remaining, clock, token);
                else if (_probe == null)
                {
                    _probe = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    return _generation;
                }
                else wait = _probe.Task.WaitAsync(token);
            }
            await wait.ConfigureAwait(false);
        }
    }

    internal bool IsCurrent(long generation) => Volatile.Read(ref _generation) == generation;

    // A local admission refusal supplies no evidence about the remote endpoint.
    internal void Complete(long generation, bool? success)
    {
        lock (_gate)
        {
            if (generation != _generation) return;
            if (success == true) _failures = 0;
            else if (success == false && (_probe != null || ++_failures >= options.DialFailureThreshold))
            {
                using var reading = new RetryDeadline.ClockRead();
                _openedAt = clock.GetTimestamp();
                ++_generation;
            }
            if (_probe == null) return;
            _probe.TrySetResult();
            _probe = null;
        }
    }
}
