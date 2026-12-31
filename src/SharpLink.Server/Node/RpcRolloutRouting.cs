using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;

namespace SharpLink;

/// <summary>Identifies one physical service generation across weight changes and promotion.
/// The identifier grants no access on its own.</summary>
public readonly record struct RpcGenerationId(Guid PublisherEpoch, Guid RegistrationId, long Generation);

/// <summary>Chooses a service generation when binding. The publisher must explicitly authorize selection.</summary>
public sealed class RpcGenerationSelection
{
    private readonly byte? _bucket;
    internal RpcGenerationId? Target { get; }

    private RpcGenerationSelection(RpcGenerationId? target = null, byte? bucket = null)
        => (Target, _bucket) = (target, bucket);

    /// <summary>Requests one exact generation, even at zero weight. A retired or suspended target never falls back.</summary>
    public static RpcGenerationSelection Exact(RpcGenerationId generation)
    {
        if (!Valid(generation)) throw new ArgumentOutOfRangeException(nameof(generation));
        return new(generation);
    }

    /// <summary>Applies the publisher's weight to a stable business key. Only the percentage bucket is transmitted.</summary>
    public static RpcGenerationSelection ForKey(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        return new(bucket: Bucket(key));
    }

    /// <summary>Applies the publisher's weight to the tenant authenticated by the receiving endpoint.</summary>
    public static RpcGenerationSelection ForTenant() => new();

    private static bool Valid(RpcGenerationId id) =>
        id.PublisherEpoch != Guid.Empty && id.RegistrationId != Guid.Empty && id.Generation > 0;

    // Keep the cohort stable across machines, processes and reconnects. A bounded
    // bucket space lets proxies for unrelated keys share the same authorization.
    private static byte Bucket(string key)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return (byte)(BinaryPrimitives.ReadUInt64LittleEndian(hash) % 100);
    }

    internal byte GetBucket(SharpLinkAuthenticationContext? auth)
    {
        if (_bucket.HasValue) return _bucket.Value;
        var tenant = auth?.TenantId;
        if (string.IsNullOrWhiteSpace(tenant))
            throw new SharpLinkException(SharpLinkErrorCode.AuthorizationDenied, "An authenticated tenant is required.");
        return Bucket(tenant);
    }

    // Optional suffix after the unchanged method list. Version 1 has exactly
    // one selector. Never accept a malformed selector as a default binding.
    private const byte Marker = 0x47, Version = 1, ExactKind = 1, KeyKind = 2, TenantKind = 3;

    internal void Write(BinaryWriter writer)
    {
        writer.Write(Marker);
        writer.Write(Version);
        if (Target is { } id)
        {
            writer.Write(ExactKind);
            writer.Write(id.PublisherEpoch.ToByteArray());
            writer.Write(id.RegistrationId.ToByteArray());
            writer.Write(id.Generation);
        }
        else if (_bucket is { } bucket)
        {
            writer.Write(KeyKind);
            writer.Write(bucket);
        }
        else writer.Write(TenantKind);
    }

    internal static RpcGenerationSelection Read(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 3 || bytes[0] != Marker || bytes[1] != Version) throw PeerFrame.Protocol();
        if (bytes[2] == ExactKind && bytes.Length == 43)
        {
            var id = new RpcGenerationId(new Guid(bytes[3..19]), new Guid(bytes[19..35]),
                BinaryPrimitives.ReadInt64LittleEndian(bytes[35..]));
            if (Valid(id)) return new(id);
        }
        if (bytes[2] == KeyKind && bytes.Length == 4 && bytes[3] < 100) return new(bucket: bytes[3]);
        if (bytes[2] == TenantKind && bytes.Length == 3) return ForTenant();
        throw PeerFrame.Protocol();
    }
}
