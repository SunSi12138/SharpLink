namespace SharpLink.Abstractions.Generated;

/// <summary>
/// Counts collection entries in one generated payload, including framed children.
/// Start with a default value for each root and pass it by reference to nested codecs.
/// Byte strings are scalars. A map contributes one entry per key and value pair.
/// </summary>
public struct RpcGeneratedCollectionBudget
{
    private int _used;

    /// <summary>Reserves entries before allocating storage or writing a collection.</summary>
    public void Charge(int count)
    {
        if ((uint)count > (uint)(RpcGeneratedCodecWire.MaximumCollectionItems - _used))
            throw new SharpLinkException(SharpLinkErrorCode.ResourceExhausted, "Collection expansion budget exceeded.");
        _used += count;
    }
}

/// <summary>
/// Optional capability for generated and built-in codecs that contain collections.
/// A nested call shares its parent's budget, even across assembly boundaries.
/// </summary>
public interface IRpcGeneratedCompositeCodec<T> : IRpcCodec<T>
{
    /// <summary>Writes a child of the current payload.</summary>
    void Serialize(in T value, IBufferWriter<byte> writer, ref RpcGeneratedCollectionBudget budget);

    /// <summary>Reads a child of the current payload.</summary>
    T? Deserialize(in ReadOnlySequence<byte> buffer, ref RpcGeneratedCollectionBudget budget);
}
