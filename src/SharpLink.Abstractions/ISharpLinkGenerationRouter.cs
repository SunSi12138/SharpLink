namespace SharpLink.Abstractions.Versioning;

/// <summary>Describes the two compatible generations on one physical session.</summary>
public readonly record struct SharpLinkGenerationContext(
    long ContractId, long MethodId, SharpLinkMetadata? Metadata, long PrimaryPublication, long CanaryPublication);

/// <summary>Local policy for routing a request when both service generations are available.</summary>
public interface ISharpLinkGenerationRouter
{
    /// <summary>
    /// Return true to use the candidate. Called concurrently on the request path.
    /// Implementations can inspect metadata or locally observed health and must avoid blocking.
    /// </summary>
    bool UseCanary(in SharpLinkGenerationContext context);
}

/// <summary>Splits calls between two bound generations using an allocation-free ticket counter.</summary>
public sealed class SharpLinkWeightedGenerationRouter : ISharpLinkGenerationRouter
{
    private long _counter;
    private int _weight;

    /// <summary>Initializes the local split. By default all requests stay on the primary.</summary>
    public SharpLinkWeightedGenerationRouter(int canaryWeightPercent = 0)
        => CanaryWeightPercent = canaryWeightPercent;

    /// <summary>Gets or atomically changes the percentage of requests sent to the candidate.</summary>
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

    /// <summary>Routes subsequent requests to the primary while retaining the prepared candidate.</summary>
    public void RollbackToPrimary() => Volatile.Write(ref _weight, 0);

    /// <inheritdoc />
    public bool UseCanary(in SharpLinkGenerationContext context)
        => SelectCanary(CanaryWeightPercent, ref _counter);

    internal static bool SelectCanary(int weight, ref long counter)
    {
        if (weight is 0 or 100)
            return weight == 100;
        // Spread low weights over the entire cycle instead of sending a burst
        // to a cold candidate. Each complete cycle contains exactly weight hits.
        var ticket = unchecked((ulong)Interlocked.Increment(ref counter) - 1) % 100;
        return ticket * (ulong)weight % 100 < (ulong)weight;
    }
}
