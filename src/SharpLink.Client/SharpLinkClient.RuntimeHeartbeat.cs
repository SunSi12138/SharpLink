namespace SharpLink.Client;

internal sealed partial class SharpLinkClient : ISharpLinkClientHeartbeatControl
{
    private HeartbeatConfigurationGeneration? _heartbeatConfiguration;

    public SharpLinkHeartbeatConfigurationSnapshot GetHeartbeatConfigurationSnapshot()
    {
        var current = CaptureHeartbeatConfiguration();
        return new SharpLinkHeartbeatConfigurationSnapshot(
            current.Generation,
            current.Interval,
            current.Timeout);
    }

    public void UpdateHeartbeat(TimeSpan interval, TimeSpan timeout)
        => ThrowIfHeartbeatPublicationRejected(TryUpdateHeartbeatCore(interval, timeout));

    public void UpdateHeartbeatInterval(TimeSpan interval)
        => ThrowIfHeartbeatPublicationRejected(TryUpdateHeartbeatIntervalCore(interval));

    public void UpdateHeartbeatTimeout(TimeSpan timeout)
        => ThrowIfHeartbeatPublicationRejected(TryUpdateHeartbeatTimeoutCore(timeout));

    SharpLinkRuntimeConfigurationUpdateResult ISharpLinkClientHeartbeatControl.TryUpdateHeartbeat(
        TimeSpan interval,
        TimeSpan timeout)
        => TryUpdateHeartbeatCore(interval, timeout);

    SharpLinkRuntimeConfigurationUpdateResult ISharpLinkClientHeartbeatControl.TryUpdateHeartbeatInterval(TimeSpan interval)
        => TryUpdateHeartbeatIntervalCore(interval);

    SharpLinkRuntimeConfigurationUpdateResult ISharpLinkClientHeartbeatControl.TryUpdateHeartbeatTimeout(TimeSpan timeout)
        => TryUpdateHeartbeatTimeoutCore(timeout);

    private static void ThrowIfHeartbeatPublicationRejected(SharpLinkRuntimeConfigurationUpdateResult result)
    {
        if (!result.Succeeded)
            throw new InvalidOperationException(result.Message ?? "Heartbeat configuration publication was rejected.");
    }

    private HeartbeatConfigurationGeneration CaptureHeartbeatConfiguration()
    {
        var current = Volatile.Read(ref _heartbeatConfiguration);
        if (current is not null)
            return current;

        var initial = new HeartbeatConfigurationGeneration(
            generation: 0,
            _heartbeatInterval,
            _heartbeatTimeout);
        return Interlocked.CompareExchange(ref _heartbeatConfiguration, initial, null) ?? initial;
    }

    private HeartbeatConfigurationGeneration? PublishHeartbeatConfigurationLocked(
        HeartbeatConfigurationGeneration current,
        TimeSpan interval,
        TimeSpan timeout)
    {
        if (current.Interval == interval && current.Timeout == timeout)
            return null;
        if (current.Generation == ulong.MaxValue)
            throw new InvalidOperationException("The heartbeat configuration generation is exhausted.");

        var candidate = new HeartbeatConfigurationGeneration(
            current.Generation + 1,
            interval,
            timeout);
        Volatile.Write(ref _heartbeatConfiguration, candidate);
        return current;
    }

    private async ValueTask<bool> WaitForHeartbeatScheduleAsync(
        TimeSpan delay,
        HeartbeatConfigurationGeneration generation,
        CancellationToken cancellationToken)
    {
        using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            generation.ChangedToken);
        try
        {
            await SharpLinkTimer.DelayAsync(
                delay,
                _runtimeContext.TimeProvider,
                linkedCancellation.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (
            generation.ChangedToken.IsCancellationRequested &&
            !cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    internal static void ValidateHeartbeatConfiguration(TimeSpan interval, TimeSpan timeout)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(interval, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);
        if (timeout <= interval)
            throw new ArgumentException("Heartbeat timeout must be greater than interval.");
    }

    private sealed class HeartbeatConfigurationGeneration
    {
        private readonly CancellationTokenSource _changed = new();

        internal HeartbeatConfigurationGeneration(
            ulong generation,
            TimeSpan interval,
            TimeSpan timeout)
        {
            Generation = generation;
            Interval = interval;
            Timeout = timeout;
        }

        internal ulong Generation { get; }
        internal TimeSpan Interval { get; }
        internal TimeSpan Timeout { get; }
        internal CancellationToken ChangedToken => _changed.Token;

        internal void SignalChanged()
        {
            try
            {
                _changed.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }
}
