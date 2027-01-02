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

        const long edge = uint.MaxValue;
        foreach (var frequency in new long[] { 1, 32768, 10_000_000, 1_000_000_000, edge - 1, edge, edge + 1 })
        {
            foreach (var ticks in new long[] { 0, 1, 17, 10_000_001, 300_000_000, edge - 1, edge, edge + 1 })
            {
                foreach (var origin in new long[] { 0, -17, long.MaxValue - 7, long.MinValue })
                {
                    var deadline = RpcDeadline.Create(TimeSpan.FromTicks(ticks), origin, frequency);
                    var units = (ulong)(((UInt128)(ulong)ticks * (ulong)frequency + 9_999_999) / 10_000_000);
                    foreach (var elapsed in new ulong[] { 0, units == 0 ? 0 : units - 1, units, units + 1 })
                    {
                        var clock = new Clock(unchecked(origin + (long)elapsed), frequency);
                        if (deadline.IsExpired(clock) != (elapsed >= units))
                            throw new InvalidOperationException("Expiry changed at the rounded timestamp boundary.");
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

    [Test]
    public void HalfRingShouldLimitOnlyOversizedBudgets()
    {
        const long origin = long.MaxValue - 7;
        foreach (var frequency in new long[] { 10_000_001, 1_000_000_000, uint.MaxValue, long.MaxValue })
        {
            var ticks = (long)((UInt128)long.MaxValue * (uint)TimeSpan.TicksPerSecond / (ulong)frequency);
            var maximum = TimeSpan.FromTicks(ticks);
            var saturated = RpcDeadline.Create(TimeSpan.MaxValue, origin, frequency);
            var exact = RpcDeadline.Create(maximum, origin, frequency);
            if (saturated.GetRemainingAt(origin, frequency) != maximum ||
                exact.GetRemainingAt(origin, frequency) != maximum)
                throw new InvalidOperationException("The largest unambiguous budget changed.");

            var units = (long)(((UInt128)(ulong)ticks * (ulong)frequency + 9_999_999) / 10_000_000);
            var expiry = unchecked(origin + units);
            if (saturated.IsExpired(expiry - 1) || !saturated.IsExpired(expiry) ||
                exact.IsExpired(expiry - 1) || !exact.IsExpired(expiry))
                throw new InvalidOperationException("A saturated deadline must expire at the exact modular boundary.");

            try
            {
                _ = RpcDeadline.Create(TimeSpan.FromTicks(ticks + 1), origin, frequency);
            }
            catch (ArgumentOutOfRangeException error) when (error.ParamName == "timeBudget")
            {
                continue;
            }
            throw new InvalidOperationException("An ambiguous finite deadline must be rejected.");
        }
    }

    private sealed class Clock(long now, long frequency) : TimeProvider
    {
        public override long GetTimestamp() => now;
        public override long TimestampFrequency => frequency;
    }
}
