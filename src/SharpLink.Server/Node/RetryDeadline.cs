namespace SharpLink;

// An unsent attempt can fail before it even has a timer. A retryable
// rejection opens a window spanning the stop listeners, physical cleanup
// and backoff, all charged to the one original deadline.
internal sealed class RetryDeadline(RpcDeadline deadline, TimeProvider clock)
{
    private volatile bool _deciding;
    private volatile DeadlineCancellation? _timer;

    internal void Begin(DeadlineCancellation? timer)
    {
        _timer = timer;
        _deciding = true;
    }

    internal void End()
    {
        _deciding = false;
        _timer = null;
    }

    // A provider may itself cancel a call, including from a clock read
    // holding a transport or circuit lock. Never reenter that provider to
    // arbitrate an already observed cancellation.
    [ThreadStatic] private static bool _sampling;

    internal readonly ref struct ClockRead
    {
        private readonly bool _previous;
        public ClockRead()
        {
            _previous = _sampling;
            _sampling = true;
        }
        public void Dispose() => _sampling = _previous;
    }

    internal bool Expired()
    {
        if (!_deciding) return false;
        var timer = _timer;
        if (timer?.TimedOut == true) return true;
        if (_sampling) return false;
        using var reading = new ClockRead();
        try
        {
            var limit = deadline;
            var source = clock;
            while (true)
            {
                if (limit.Source is not ForeignParentDeadline parent) return limit.IsExpired(source);
                if (parent.Current(limit).IsExpired(source)) return true;
                var ancestor = parent.Parent;
                if (!ancestor.Deadline.HasValue || ancestor.Clock == null) return false;
                limit = ancestor.Deadline;
                source = ancestor.Clock;
            }
        }
        catch (Exception)
        {
            // Failed samples cannot erase a deadline that actually fired.
            return timer?.TimedOut == true;
        }
    }
}
