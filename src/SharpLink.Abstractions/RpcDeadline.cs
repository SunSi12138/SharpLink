namespace SharpLink.Abstractions;

/// <summary>
/// Represents a process-local RPC lifetime boundary using a monotonic timestamp origin and budget.
/// </summary>
internal readonly struct RpcDeadline
{
    private const long AbsoluteTimestampMode = -1;

    private readonly long _timestampOrigin;
    // Zero is the default (absent) deadline, -1 identifies a raw absolute
    // timestamp, and Create validates a strictly positive budget frequency.
    private readonly long _timestampFrequency;
    private readonly TimeSpan _timeBudget;

    private RpcDeadline(long timestamp)
    {
        _timestampUnits = unchecked((ulong)timestamp);
        _timestampOrigin = 0;
        _timestampFrequency = AbsoluteTimestampMode;
        _timeBudget = default;
    }

    private RpcDeadline(
        ulong timestampUnits,
        long timestampOrigin,
        long timestampFrequency,
        TimeSpan timeBudget)
    {
        _timestampUnits = timestampUnits;
        _timestampOrigin = timestampOrigin;
        _timestampFrequency = timestampFrequency;
        _timeBudget = timeBudget;
    }

    // Set by a receiving native or JSON session. Explicit gateway mounts create
    // their own budget under independent ingress and upstream authorization.
    // Keep a single reference on the deadline. Only a projection between
    // different clocks needs more than the original direction's identity.
    internal IRpcDeadlineSource? Source { get; init; }
    internal RpcDeadlineOrigin? Origin
    {
        get => Source?.Origin;
        init => Source = value;
    }

    internal bool HasValue => _timestampFrequency != 0;
    private bool UsesTimeBudget => _timestampFrequency > 0;

    /// <summary>
    /// Saturating projection retained for diagnostics and legacy internal tests. Expiry and ordering
    /// for deadlines created from a TimeBudget never depend on this signed absolute value.
    /// </summary>
    private readonly ulong _timestampUnits;

    internal long Timestamp
    {
        get
        {
            if (!UsesTimeBudget)
                return unchecked((long)_timestampUnits);
            var projected = (Int128)_timestampOrigin + _timestampUnits;
            return projected >= long.MaxValue ? long.MaxValue : (long)projected;
        }
    }

    internal static RpcDeadline Create(TimeSpan timeBudget, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentOutOfRangeException.ThrowIfLessThan(timeBudget, TimeSpan.Zero);
        var timestampNow = timeProvider.GetTimestamp();
        return Create(timeBudget, timestampNow, timeProvider.TimestampFrequency);
    }

    internal static RpcDeadline Create(
        TimeSpan timeBudget,
        long timestampNow,
        long timestampFrequency)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(timeBudget, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timestampFrequency, 0);
        // Even uint.MaxValue squared leaves room in a ulong for the ceiling bias.
        // Dividing by TicksPerSecond then puts the result strictly inside half a ring.
        if (timeBudget.Ticks <= uint.MaxValue && timestampFrequency <= uint.MaxValue)
        {
            var numerator = (ulong)timeBudget.Ticks * (ulong)timestampFrequency;
            var units = (numerator + (TimeSpan.TicksPerSecond - 1)) / TimeSpan.TicksPerSecond;
            return new RpcDeadline(units, timestampNow, timestampFrequency, timeBudget);
        }

        return CreateWide(timeBudget, timestampNow, timestampFrequency);
    }

    internal static RpcDeadline FromTimestamp(long timestamp)
        => new(timestamp);

    internal bool IsExpired(TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        if (!HasValue)
            return false;
        return UsesTimeBudget
            ? unchecked((ulong)(timeProvider.GetTimestamp() - _timestampOrigin)) >= _timestampUnits
            : Timestamp <= timeProvider.GetTimestamp();
    }

    internal bool IsExpired(long timestamp)
    {
        if (!HasValue)
            return false;
        return UsesTimeBudget
            ? unchecked((ulong)(timestamp - _timestampOrigin)) >= _timestampUnits
            : Timestamp <= timestamp;
    }

    internal bool WouldExpireBeforeOrAt(
        TimeSpan delay,
        TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentOutOfRangeException.ThrowIfLessThan(delay, TimeSpan.Zero);
        if (!HasValue)
            return false;
        return GetRemaining(timeProvider) <= delay;
    }

    internal bool IsEarlierOrEqual(RpcDeadline other, long timestampNow)
    {
        if (!HasValue)
            return false;
        if (!other.HasValue)
            return true;
        if (UsesTimeBudget && other.UsesTimeBudget)
            return GetBudgetRemaining(timestampNow) <= other.GetBudgetRemaining(timestampNow);
        return Timestamp <= other.Timestamp;
    }

    internal TimeSpan GetRemaining(TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        if (!HasValue)
            return TimeSpan.MaxValue;
        return UsesTimeBudget
            ? GetBudgetRemaining(timeProvider.GetTimestamp())
            : GetRemaining(Timestamp, timeProvider.GetTimestamp(), timeProvider.TimestampFrequency);
    }

    internal TimeSpan GetRemainingAt(long timestampNow, long timestampFrequency)
    {
        if (!HasValue)
            return TimeSpan.MaxValue;
        return UsesTimeBudget
            ? GetBudgetRemaining(timestampNow)
            : GetRemaining(Timestamp, timestampNow, timestampFrequency);
    }

    private TimeSpan GetBudgetRemaining(long timestampNow)
    {
        var elapsed = SharpLinkTime.GetElapsed(
            _timestampOrigin,
            timestampNow,
            _timestampFrequency);
        if (elapsed >= _timeBudget)
            return TimeSpan.Zero;
        return _timeBudget - elapsed;
    }

    private static RpcDeadline CreateWide(TimeSpan timeBudget, long timestampNow, long timestampFrequency)
    {
        // A 64-bit timestamp alone cannot recover how many complete counter rings elapsed between
        // observations. Use the standard modular-clock contract: every ordinary finite RPC
        // lifetime must fit strictly inside one half ring, where elapsed/ordering remains
        // unambiguous. TimeSpan.MaxValue is the existing public "far future" saturation value;
        // preserve that API contract by saturating it to the largest unambiguous budget for the
        // supplied provider instead of rejecting it (about 292 years at 1 GHz).
        var numerator = (UInt128)(ulong)timeBudget.Ticks * (ulong)timestampFrequency;
        var denominator = (UInt128)TimeSpan.TicksPerSecond;
        // ceil(n / d) < 2^63 iff n <= (2^63 - 1) * d. Compare before dividing so
        // the only rounded conversion uses the final, possibly saturated budget.
        var maximumNumerator = (UInt128)long.MaxValue * denominator;
        if (numerator > maximumNumerator)
        {
            if (timeBudget != TimeSpan.MaxValue)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(timeBudget),
                    "The finite RPC lifetime must fit within half of the TimeProvider timestamp counter ring.");
            }

            var maximumTicks = maximumNumerator / (ulong)timestampFrequency;
            if (maximumTicks == 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(timeBudget),
                    "The TimeProvider timestamp frequency cannot represent a positive finite RPC lifetime.");
            }
            timeBudget = TimeSpan.FromTicks((long)maximumTicks);
            numerator = maximumTicks * (ulong)timestampFrequency;
        }

        var units = (ulong)((numerator + denominator - 1) / denominator);
        return new RpcDeadline(units, timestampNow, timestampFrequency, timeBudget);
    }

    internal static TimeSpan GetRemaining(
        long deadlineTimestamp,
        long timestampNow,
        long timestampFrequency)
        => SharpLinkTime.GetRemaining(deadlineTimestamp, timestampNow, timestampFrequency);
}

internal interface IRpcDeadlineSource
{
    RpcDeadlineOrigin? Origin { get; }
}

// One local restriction per receiving direction, never serialized. Do not
// retain the session, credentials, claims or metadata on a saved deadline.
internal sealed class RpcDeadlineOrigin : IRpcDeadlineSource
{
    RpcDeadlineOrigin IRpcDeadlineSource.Origin => this;
    private readonly string? _subject, _tenant;
    private readonly IReadOnlySet<string>? _scopes;
    private readonly DateTimeOffset? _expires;
    private readonly TimeProvider? _clock;

    internal RpcDeadlineOrigin(SharpLinkAuthenticationContext? identity, TimeProvider clock)
    {
        _subject = identity?.Subject;
        _tenant = identity?.TenantId;
        _scopes = identity?.Scopes;
        _expires = identity?.ExpiresAt;
        if (_expires != null) _clock = clock;
    }

    internal bool Allows(SharpLinkAuthenticationContext? target)
        => target != null && !string.IsNullOrWhiteSpace(_subject) &&
            _subject == target.Subject && _tenant == target.TenantId &&
            (ReferenceEquals(_scopes, target.Scopes) || _scopes!.SetEquals(target.Scopes));

    internal void CheckExpiry()
    {
        if (_expires is { } expires && expires <= _clock!.GetUtcNow())
            throw new SharpLinkException(SharpLinkErrorCode.AuthenticationExpired, "The parent identity has expired.");
    }

    internal static SharpLinkException Denied()
        => new(SharpLinkErrorCode.AuthorizationDenied, "The child session is outside the parent identity scope.");
}
