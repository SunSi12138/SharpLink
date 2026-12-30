namespace SharpLink.Runtime;

internal sealed class PortableTimestampCodec : IRpcCodec<PortableTimestamp>
{
    internal static readonly PortableTimestampCodec Instance = new();

    public void Serialize(in PortableTimestamp value, IBufferWriter<byte> writer)
        => RpcGeneratedCodecWire.WritePortableTimestamp(writer, value);

    public PortableTimestamp Deserialize(in ReadOnlySequence<byte> buffer)
    {
        CodecHelpers.EnsureExactSize(buffer, sizeof(long));
        var reader = new SequenceReader<byte>(buffer);
        return RpcGeneratedCodecWire.ReadPortableTimestamp(ref reader);
    }
}

internal sealed class PortableUuidCodec : IRpcCodec<PortableUuid>
{
    internal static readonly PortableUuidCodec Instance = new();

    public void Serialize(in PortableUuid value, IBufferWriter<byte> writer)
        => RpcGeneratedCodecWire.WritePortableUuid(writer, value);

    public PortableUuid Deserialize(in ReadOnlySequence<byte> buffer)
    {
        CodecHelpers.EnsureExactSize(buffer, 16);
        var reader = new SequenceReader<byte>(buffer);
        return RpcGeneratedCodecWire.ReadPortableUuid(ref reader);
    }
}

// BuiltInNullable always includes the entire scalar, zero-filled when absent.
internal sealed class NullablePortableCodec<T>(IRpcCodec<T> scalar, int width) : IRpcCodec<T?> where T : struct
{
    public void Serialize(in T? value, IBufferWriter<byte> writer)
    {
        RpcGeneratedCodecWire.WriteBoolean(writer, value.HasValue);
        if (value.HasValue)
            scalar.Serialize(value.GetValueOrDefault(), writer);
        else
        {
            writer.GetSpan(width)[..width].Clear();
            writer.Advance(width);
        }
    }

    public T? Deserialize(in ReadOnlySequence<byte> buffer)
    {
        CodecHelpers.EnsureExactSize(buffer, 1 + width);
        var reader = new SequenceReader<byte>(buffer);
        if (RpcGeneratedCodecWire.ReadBoolean(ref reader))
            return scalar.Deserialize(buffer.Slice(1));

        while (reader.TryRead(out var padding))
        {
            if (padding != 0)
                throw new SharpLinkException(SharpLinkErrorCode.DataLoss, "Nonzero padding for a null portable scalar.");
        }
        return null;
    }
}
