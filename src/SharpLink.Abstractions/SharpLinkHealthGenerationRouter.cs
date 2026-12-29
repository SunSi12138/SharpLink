namespace SharpLink.Abstractions.Versioning;

/// <summary>Stops sending traffic to the candidate when a local sample window becomes unhealthy.</summary>
/// <remarks>
/// Supply this as the outermost router to PrepareCanaryAsync or WatchCanary. All bindings
/// using the same instance share a window. A failed request is returned to its caller as
/// usual. Automatic rollback affects only subsequent selections while the pair exists.
/// </remarks>
public sealed class SharpLinkHealthGenerationRouter : ISharpLinkGenerationRouter
{
    private readonly ISharpLinkGenerationRouter _policy;
    private volatile Window _window;

    /// <summary>
    /// Routes through <paramref name="policy"/> until at least <paramref name="failurePercent"/>
    /// percent of a complete window of <paramref name="sampleSize"/> candidate attempts fail.
    /// Optionally also count successes slower than <paramref name="maxLatency"/> as failures.
    /// </summary>
    public SharpLinkHealthGenerationRouter(ISharpLinkGenerationRouter policy, int sampleSize = 20,
        int failurePercent = 25, TimeSpan? maxLatency = null)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleSize);
        if (failurePercent is < 1 or > 100)
            throw new ArgumentOutOfRangeException(nameof(failurePercent));
        if (maxLatency <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(maxLatency));
        _policy = policy;
        _window = new Window(sampleSize, failurePercent, maxLatency);
    }

    /// <summary>Gets whether the current window has stopped candidate selection.</summary>
    public bool IsRolledBack => _window.IsRolledBack;

    /// <summary>Immediately stops candidate selection until reset.</summary>
    public void RollbackToPrimary() => _window.RollbackToPrimary();

    /// <summary>Starts a fresh window. Late completions from earlier windows cannot trip this one.</summary>
    public void Reset() => _window = _window.Restart();

    /// <inheritdoc />
    public bool UseCanary(in SharpLinkGenerationContext context)
        => !IsRolledBack && _policy.UseCanary(in context);

    internal Window CurrentWindow => _window;

    // A physical attempt retains only its original counters and thresholds. It
    // cannot retain a custom policy or resurrect a detached proxy or assembly.
    internal sealed class Window(int size, int percent, TimeSpan? maxLatency)
    {
        // Upper word = completed attempts, lower word = failures. A negative
        // value latches rollback. One CAS closes a full window without losing
        // concurrent completions or allowing an old writer to undo a rollback.
        private long _state;
        internal bool MeasureLatency => maxLatency.HasValue;
        internal bool IsRolledBack => Volatile.Read(ref _state) < 0;
        internal void RollbackToPrimary() => Interlocked.Exchange(ref _state, -1);
        internal Window Restart() => new(size, percent, maxLatency);

        internal void Record(bool failed, TimeSpan elapsed)
        {
            var bad = failed || elapsed > maxLatency;
            var state = Volatile.Read(ref _state);
            while (state >= 0)
            {
                var count = (state >> 32) + 1;
                var errors = unchecked((uint)state) + (bad ? 1L : 0L);
                var next = count == size
                    ? errors * 100 >= count * percent ? -1L : 0L
                    : (count << 32) | errors;
                var observed = Interlocked.CompareExchange(ref _state, next, state);
                if (observed == state)
                    return;
                state = observed;
            }
        }
    }
}
