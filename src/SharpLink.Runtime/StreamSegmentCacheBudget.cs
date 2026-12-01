namespace SharpLink.Runtime;

// Shared by all closed item types. The byte budget covers array element storage;
// object/array headers are separately bounded by the segment-count limit. Active
// dispatchers and their existing instance-retained segments are outside this cache.
internal sealed class StreamSegmentCacheBudget
{
    internal const long MaxRetainedPayloadBytes = 1024 * 1024;
    internal const int MaxRetainedSegments = 256;
    internal static readonly StreamSegmentCacheBudget Shared = new();

    internal readonly Lock Gate = new();
    internal int RetainedCount { get; private set; }
    internal long RetainedPayloadBytes { get; private set; }

    // Caller holds Gate, also protecting the corresponding typed bucket heads.
    internal bool TryReserve(long payloadBytes)
    {
        if (RetainedCount == MaxRetainedSegments ||
            payloadBytes > MaxRetainedPayloadBytes - RetainedPayloadBytes)
            return false;
        RetainedCount++;
        RetainedPayloadBytes += payloadBytes;
        return true;
    }

    internal void Release(long payloadBytes)
    {
        RetainedCount--;
        RetainedPayloadBytes -= payloadBytes;
    }
}

internal readonly record struct StreamSegmentCacheSnapshot(
    int TypeCount,
    long TypePayloadBytes,
    int GlobalCount,
    long GlobalPayloadBytes,
    int MaxTypeCount,
    int MaxGlobalCount,
    long MaxGlobalPayloadBytes);
