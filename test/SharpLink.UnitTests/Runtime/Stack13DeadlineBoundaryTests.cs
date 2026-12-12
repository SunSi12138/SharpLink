namespace SharpLink.UnitTests.Runtime;

public sealed class Stack13DeadlineBoundaryTests
{
    private static void VerifyMissingAndSignedDeadlineBoundaries()
    {
        var absent = default(RpcDeadline);
        if (absent.HasValue || absent.IsExpired(long.MaxValue))
            throw new InvalidOperationException("Default must remain an absent deadline.");

        foreach (var timestamp in new[] { long.MinValue, -1L, 0L, 1L, long.MaxValue })
        {
            var absolute = RpcDeadline.FromTimestamp(timestamp);
            if (!absolute.HasValue || absolute.Timestamp != timestamp || !absolute.IsExpired(timestamp) ||
                timestamp != long.MinValue && absolute.IsExpired(timestamp - 1))
            {
                throw new InvalidOperationException("The full signed absolute timestamp must remain valid.");
            }
        }

        var zeroBudget = RpcDeadline.Create(TimeSpan.Zero, timestampNow: 0, timestampFrequency: 1);
        if (!zeroBudget.HasValue || !zeroBudget.IsExpired(0))
            throw new InvalidOperationException("An immediate budget is a real deadline.");
    }

    [Test]
    public void CachedExpiryShouldMatchRemainingAtRoundingAndWrapBoundaries()
    {
        VerifyMissingAndSignedDeadlineBoundaries();

        foreach (var frequency in new long[] { 1, 32768, 10_000_000, 1_000_000_000 })
        {
            foreach (var ticks in new long[] { 0, 1, 17, 10_000_001, 300_000_000 })
            {
                foreach (var origin in new long[] { 0, -17, long.MaxValue - 7, long.MinValue })
                {
                    var deadline = RpcDeadline.Create(TimeSpan.FromTicks(ticks), origin, frequency);
                    var units = (ulong)(((UInt128)(ulong)ticks * (ulong)frequency + 9_999_999) / 10_000_000);
                    foreach (var elapsed in new ulong[] { 0, units == 0 ? 0 : units - 1, units, units + 1 })
                    {
                        var clock = new Clock(unchecked(origin + (long)elapsed), frequency);
                        if (deadline.IsExpired(clock) != (deadline.GetRemaining(clock) == TimeSpan.Zero))
                            throw new InvalidOperationException("Expiry diverged from remaining budget.");
                    }
                    var expected = SharpLinkTime.AddDuration(origin, TimeSpan.FromTicks(ticks), frequency);
                    if (deadline.Timestamp != expected)
                        throw new InvalidOperationException("Diagnostic timestamp changed.");
                }
            }
        }
    }

    private sealed class Clock(long now, long frequency) : TimeProvider
    {
        public override long GetTimestamp() => now;
        public override long TimestampFrequency => frequency;
    }
}
