namespace SharpLink.Abstractions;

/// <summary>
/// A UTC instant encoded as signed little-endian 100 ns ticks since 0001-01-01 UTC
/// (<see cref="SchemaTypeKind.Timestamp"/>). The default value is that epoch.
/// </summary>
public readonly record struct PortableTimestamp
{
    private readonly long _ticks;

    /// <summary>Creates a portable timestamp without any local time zone conversion.</summary>
    /// <exception cref="ArgumentException">The value does not have UTC kind.</exception>
    public PortableTimestamp(DateTime value)
    {
        if (value.Kind != DateTimeKind.Utc)
            throw new ArgumentException("A portable timestamp requires DateTimeKind.Utc.", nameof(value));
        _ticks = value.Ticks;
    }

    /// <summary>Gets the represented instant with <see cref="DateTimeKind.Utc"/> kind.</summary>
    public DateTime Value => new(_ticks, DateTimeKind.Utc);
}

/// <summary>
/// A UUID encoded as 16 bytes in RFC 4122 network order (<see cref="SchemaTypeKind.Uuid"/>).
/// </summary>
/// <param name="Value">The identifier in its CLR representation.</param>
public readonly record struct PortableUuid(Guid Value);
