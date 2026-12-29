namespace SharpLink.Abstractions.Versioning;

/// <summary>Routes a stable cohort by one ordinal request metadata value.</summary>
/// <remarks>
/// The same value stays in the same bucket across calls, methods, connections and processes.
/// Missing, empty or ambiguous values stay on the primary. Metadata is not proof of identity.
/// </remarks>
public sealed class SharpLinkStickyGenerationRouter : ISharpLinkGenerationRouter
{
    private readonly string _key;
    private readonly string? _requiredValue;
    private int _weight;

    /// <summary>
    /// Selects a percentage of values of <paramref name="metadataKey"/>. If supplied,
    /// <paramref name="requiredValue"/> also requires an exact match before bucketing.
    /// </summary>
    public SharpLinkStickyGenerationRouter(string metadataKey, int canaryWeightPercent = 100,
        string? requiredValue = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(metadataKey);
        if (requiredValue is { Length: 0 })
            throw new ArgumentException("A routing value cannot be empty.", nameof(requiredValue));
        _key = metadataKey;
        _requiredValue = requiredValue;
        CanaryWeightPercent = canaryWeightPercent;
    }

    /// <summary>Gets or sets the percentage of eligible buckets sent to the candidate, from 0 to 100.</summary>
    public int CanaryWeightPercent
    {
        get => Volatile.Read(ref _weight);
        set
        {
            if (value is < 0 or > 100)
                throw new ArgumentOutOfRangeException(nameof(value));
            Volatile.Write(ref _weight, value);
        }
    }

    /// <summary>Sets the weight to zero, retaining the two bindings.</summary>
    public void RollbackToPrimary() => Volatile.Write(ref _weight, 0);

    /// <inheritdoc />
    public bool UseCanary(in SharpLinkGenerationContext context)
    {
        var weight = CanaryWeightPercent;
        if (weight == 0 || context.Metadata is not { } metadata)
            return false;
        string? value = null;
        for (var i = 0; i < metadata.Count; ++i)
        {
            var entry = metadata[i];
            if (entry.Key != _key)
                continue;
            if (value is not null || entry.Value.Length == 0)
                return false;
            value = entry.Value;
        }
        return value is not null && (_requiredValue is null || value == _requiredValue) &&
            (weight == 100 || Bucket(value) < weight);
    }

    // FNV-1a over UTF-16LE, including both bytes of each code unit. Use the high
    // bits to distribute short sequential identifiers. Never retain tenant keys.
    private static int Bucket(string value)
    {
        uint hash = 2166136261;
        foreach (var c in value)
        {
            hash = unchecked((hash ^ (byte)c) * 16777619);
            hash = unchecked((hash ^ (uint)(c >> 8)) * 16777619);
        }
        return (int)(((ulong)hash * 100) >> 32);
    }
}
