namespace SharpLink.Runtime;

/// <summary>Overrides the profile-derived session batching threshold and maximum batching delay.</summary>
internal readonly record struct RpcSessionFlushOptions(int FlushSizeThreshold, TimeSpan MaxLatency)
{
    /// <summary>Creates and validates an explicit timed batching policy.</summary>
    internal static RpcSessionFlushOptions Create(int flushSizeThreshold, TimeSpan maxLatency)
    {
        Validate(flushSizeThreshold, maxLatency);
        return new RpcSessionFlushOptions(flushSizeThreshold, maxLatency);
    }

    /// <summary>Validates an explicit timed batching policy.</summary>
    internal static void Validate(int flushSizeThreshold, TimeSpan maxLatency)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(flushSizeThreshold, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maxLatency, TimeSpan.Zero);
    }
}
