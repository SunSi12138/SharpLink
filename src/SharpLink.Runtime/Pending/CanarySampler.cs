namespace SharpLink.Runtime;

// Only the selected candidate has a sampler. Its tiny cache is tied to that
// binding and never stored in a static pool. The pending table's winner is
// the sole owner from successful append until completion.
internal sealed class CanarySampler(SharpLinkHealthGenerationRouter policy)
{
    private readonly Sample?[] _cache = new Sample?[64];

    internal Sample Start(long id, SharpLinkInvocationObservation? response)
    {
        var index = (int)(id & (_cache.Length - 1));
        var sample = Interlocked.Exchange(ref _cache[index], null) ?? new Sample(_cache, index);
        sample.Begin(policy.CurrentWindow, response);
        return sample;
    }

    internal sealed class Sample(Sample?[] cache, int index)
    {
        private SharpLinkHealthGenerationRouter.Window? _window;
        private long _start;
        internal SharpLinkInvocationObservation? Response { get; private set; }

        internal void Begin(SharpLinkHealthGenerationRouter.Window window, SharpLinkInvocationObservation? response)
        {
            _window = window;
            Response = response;
            if (window.MeasureLatency)
                _start = Stopwatch.GetTimestamp();
        }

        internal void Finish(PendingCallCompletionReason reason, Exception? exception)
        {
            var window = _window!;
            Response = null;
            _window = null;
            // A final output frame can carry either EOF or a remote exception.
            // Local cancellation and abandonment also have exceptions, but do
            // not count as failed candidate attempts.
            if (reason is PendingCallCompletionReason.Response or PendingCallCompletionReason.RemoteStreamComplete)
                window.Record(exception is not null, window.MeasureLatency ? Stopwatch.GetElapsedTime(_start) : default);
            else if (reason is PendingCallCompletionReason.RemoteError or PendingCallCompletionReason.StreamDecodeFailure
                     or PendingCallCompletionReason.DeadlineExceeded)
                window.Record(true, default);

            Volatile.Write(ref cache[index], this);
        }
    }
}
