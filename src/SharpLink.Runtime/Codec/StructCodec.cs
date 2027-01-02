using System.Collections.Immutable;
using System.Text;

namespace SharpLink.Runtime;

internal sealed class UnsafeBlitCodec<T> : IRpcCodec<T>
{
    internal static readonly UnsafeBlitCodec<T> Instance = new();

    static UnsafeBlitCodec()
    {
        // IsReferenceOrContainsReferences 是 JIT Intrinsic，性能极高
        if (RuntimeHelpers.IsReferenceOrContainsReferences<T>())
        {
            throw new InvalidOperationException(
                $"Type {typeof(T)} contains references and cannot be used with BlitCodec.");
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Serialize(in T value, IBufferWriter<byte> writer)
    {
        var size = Unsafe.SizeOf<T>();
        Unsafe.WriteUnaligned(ref MemoryMarshal.GetReference(writer.GetSpan(size)), value);
        writer.Advance(size);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public T Deserialize(in ReadOnlySequence<byte> buffer)
        => CodecHelpers.ReadUnmanaged<T>(buffer);
}

internal abstract class BuiltInCollectionCodec<T> : IRpcGeneratedCompositeCodec<T>
{
    public void Serialize(in T value, IBufferWriter<byte> writer)
    {
        var budget = new RpcGeneratedCollectionBudget();
        Serialize(value, writer, ref budget);
    }

    public T? Deserialize(in ReadOnlySequence<byte> buffer)
    {
        var budget = new RpcGeneratedCollectionBudget();
        return Deserialize(buffer, ref budget);
    }

    public abstract void Serialize(in T value, IBufferWriter<byte> writer, ref RpcGeneratedCollectionBudget budget);
    public abstract T? Deserialize(in ReadOnlySequence<byte> buffer, ref RpcGeneratedCollectionBudget budget);
}

internal sealed class BlitArrayCodec<T> : BuiltInCollectionCodec<T[]?> where T : unmanaged
{
    internal static readonly BlitArrayCodec<T> Instance = new();

    static BlitArrayCodec()
    {
        // 安全检查：确保 T 是 unmanaged，否则 AsBytes 行为未定义或不安全
        if (RuntimeHelpers.IsReferenceOrContainsReferences<T>())
        {
            throw new InvalidOperationException($"Type {typeof(T)} is not unmanaged/blittable.");
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public override void Serialize(in T[]? value, IBufferWriter<byte> writer, ref RpcGeneratedCollectionBudget budget)
    {
        if (value is null)
        {
            Unsafe.WriteUnaligned(ref MemoryMarshal.GetReference(writer.GetSpan(4)), -1);
            writer.Advance(4);
            return;
        }

        if (typeof(T) != typeof(byte)) budget.Charge(value.Length);
        var span = writer.GetSpan(4); // 先拿4字节
        Unsafe.WriteUnaligned(ref MemoryMarshal.GetReference(span), value.Length);
        writer.Advance(4);

        if (value.Length <= 0) return;

        var byteSpan = MemoryMarshal.AsBytes(new ReadOnlySpan<T>(value));
        CodecHelpers.EnsureSerializablePayloadLength(byteSpan.Length, nameof(value));
        var dest = writer.GetSpan(byteSpan.Length);
        byteSpan.CopyTo(dest);
        writer.Advance(byteSpan.Length);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public override T[]? Deserialize(in ReadOnlySequence<byte> buffer, ref RpcGeneratedCollectionBudget budget)
    {
        if (buffer.FirstSpan.Length < 4) return ReadSlow(buffer, ref budget);

        var length = CodecHelpers.ReadInt32(buffer);
        var byteCount = CodecHelpers.GetValidatedCollectionByteCount<T>(buffer, length, ref budget);
        switch (length)
        {
            case -1:
                return null;
            case 0:
                return [];
        }

        if (typeof(T) == typeof(byte) && length >= 128 * 1024)
            return ReadLargeBytes(buffer, length);

        var array = new T[length];

        var destBytes = MemoryMarshal.AsBytes(array.AsSpan());

        var payload = buffer.Slice(4);

        if (payload.FirstSpan.Length >= byteCount)
        {
            Unsafe.CopyBlockUnaligned(
                ref MemoryMarshal.GetReference(destBytes),
                ref MemoryMarshal.GetReference(payload.FirstSpan),
                (uint)byteCount);
        }
        else
        {
            payload.Slice(0, byteCount).CopyTo(destBytes);
        }

        if (RequiresSemanticValidation())
            CodecHelpers.ValidateBlitElements(array);
        return array;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static T[]? ReadSlow(ReadOnlySequence<byte> buffer, ref RpcGeneratedCollectionBudget budget)
    {
        var length = CodecHelpers.ReadInt32(buffer);
        var byteCount = CodecHelpers.GetValidatedCollectionByteCount<T>(buffer, length, ref budget);
        if (length == -1) return null;
        if (length == 0) return [];

        if (typeof(T) == typeof(byte) && length >= 128 * 1024)
            return ReadLargeBytes(buffer, length);

        var array = new T[length];
        buffer.Slice(sizeof(int), byteCount).CopyTo(MemoryMarshal.AsBytes(array.AsSpan()));
        if (RequiresSemanticValidation())
            CodecHelpers.ValidateBlitElements(array);
        return array;
    }

    // Both callers validate the wire length before allocating. A custom
    // sequence can still report inconsistent segment offsets, so account
    // for actual bytes copied before publishing an uninitialized allocation.
    private static T[] ReadLargeBytes(in ReadOnlySequence<byte> buffer, int length)
    {
        var payload = buffer.Slice(sizeof(int));
        var array = GC.AllocateUninitializedArray<T>(length);
        var remaining = MemoryMarshal.AsBytes(array.AsSpan());
        foreach (var segment in payload)
        {
            var bytes = segment.Span;
            if (!bytes.TryCopyTo(remaining))
                throw new SharpLinkException(SharpLinkErrorCode.DataLoss, "Byte array segments exceed the declared length.");
            remaining = remaining[bytes.Length..];
        }
        if (!remaining.IsEmpty)
            throw new SharpLinkException(SharpLinkErrorCode.DataLoss, "Byte array segments do not fill the declared length.");
        return array;
    }

    internal static T[] DeserializeRequired(in ReadOnlySequence<byte> buffer, ref RpcGeneratedCollectionBudget budget)
        => Instance.Deserialize(buffer, ref budget) ?? throw new SharpLinkException(
            SharpLinkErrorCode.DataLoss,
            "A non-nullable memory payload used the reserved null collection marker.");

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool RequiresSemanticValidation()
        => typeof(T) == typeof(bool) || typeof(T) == typeof(Rune) || typeof(T) == typeof(decimal) ||
           typeof(T) == typeof(DateOnly) || typeof(T) == typeof(DateTime) || typeof(T) == typeof(TimeOnly);
}

internal sealed class BlitListCodec<T> : BuiltInCollectionCodec<List<T>?> where T : unmanaged
{
    internal static readonly BlitListCodec<T> Instance = new();

    static BlitListCodec()
    {
        if (RuntimeHelpers.IsReferenceOrContainsReferences<T>())
            throw new InvalidOperationException($"Type {typeof(T)} is not unmanaged.");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public override void Serialize(in List<T>? value, IBufferWriter<byte> writer, ref RpcGeneratedCollectionBudget budget)
    {
        if (value is null)
        {
            Unsafe.WriteUnaligned(ref MemoryMarshal.GetReference(writer.GetSpan(4)), -1);
            writer.Advance(4);
            return;
        }

        // 零开销获取 List 内部的 Span
        ReadOnlySpan<T> span = CollectionsMarshal.AsSpan(value);
        if (typeof(T) != typeof(byte)) budget.Charge(span.Length);

        // 写入长度
        var headerSpan = writer.GetSpan(4);
        Unsafe.WriteUnaligned(ref MemoryMarshal.GetReference(headerSpan), span.Length);
        writer.Advance(4);

        if (span.Length <= 0) return;
        var byteSpan = MemoryMarshal.AsBytes(span);
        CodecHelpers.EnsureSerializablePayloadLength(byteSpan.Length, nameof(value));
        var dest = writer.GetSpan(byteSpan.Length);
        byteSpan.CopyTo(dest);
        writer.Advance(byteSpan.Length);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public override List<T>? Deserialize(in ReadOnlySequence<byte> buffer, ref RpcGeneratedCollectionBudget budget)
    {
        var length = CodecHelpers.ReadInt32(buffer);
        var byteCount = CodecHelpers.GetValidatedCollectionByteCount<T>(buffer, length, ref budget);
        if (length == -1)
            return null;
        if (length == 0)
            return [];

        var list = new List<T>(length);
        CollectionsMarshal.SetCount(list, length);
        buffer.Slice(sizeof(int), byteCount)
            .CopyTo(MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(list)));
        if (RequiresSemanticValidation())
            CodecHelpers.ValidateBlitElements(CollectionsMarshal.AsSpan(list));
        return list;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool RequiresSemanticValidation()
        => typeof(T) == typeof(bool) || typeof(T) == typeof(Rune) || typeof(T) == typeof(decimal) ||
           typeof(T) == typeof(DateOnly) || typeof(T) == typeof(DateTime) || typeof(T) == typeof(TimeOnly);
}

internal sealed class BlitMemoryCodec<T> : BuiltInCollectionCodec<Memory<T>> where T : unmanaged
{
    internal static readonly BlitMemoryCodec<T> Instance = new();

    static BlitMemoryCodec()
    {
        if (RuntimeHelpers.IsReferenceOrContainsReferences<T>())
            throw new InvalidOperationException($"Type {typeof(T)} is not unmanaged.");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public override void Serialize(in Memory<T> value, IBufferWriter<byte> writer, ref RpcGeneratedCollectionBudget budget)
    {
        ReadOnlySpan<T> span = value.Span;
        if (typeof(T) != typeof(byte)) budget.Charge(span.Length);

        // 写入长度
        var header = writer.GetSpan(4);
        Unsafe.WriteUnaligned(ref MemoryMarshal.GetReference(header), span.Length);
        writer.Advance(4);

        if (span.Length <= 0) return;
        var byteSpan = MemoryMarshal.AsBytes(span);
        CodecHelpers.EnsureSerializablePayloadLength(byteSpan.Length, nameof(value));
        var dest = writer.GetSpan(byteSpan.Length);
        byteSpan.CopyTo(dest);
        writer.Advance(byteSpan.Length);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public override Memory<T> Deserialize(in ReadOnlySequence<byte> buffer, ref RpcGeneratedCollectionBudget budget)
        => BlitArrayCodec<T>.DeserializeRequired(buffer, ref budget).AsMemory();
}

internal sealed class BlitReadOnlyMemoryCodec<T> : BuiltInCollectionCodec<ReadOnlyMemory<T>> where T : unmanaged
{
    internal static readonly BlitReadOnlyMemoryCodec<T> Instance = new();
    static BlitReadOnlyMemoryCodec()
    {
        if (RuntimeHelpers.IsReferenceOrContainsReferences<T>())
            throw new InvalidOperationException($"Type {typeof(T)} is not unmanaged.");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public override void Serialize(in ReadOnlyMemory<T> value, IBufferWriter<byte> writer, ref RpcGeneratedCollectionBudget budget)
    {
        var span = value.Span;
        if (typeof(T) != typeof(byte)) budget.Charge(span.Length);

        Unsafe.WriteUnaligned(ref MemoryMarshal.GetReference(writer.GetSpan(4)), span.Length);
        writer.Advance(4);

        if (span.Length <= 0) return;
        var byteSpan = MemoryMarshal.AsBytes(span);
        CodecHelpers.EnsureSerializablePayloadLength(byteSpan.Length, nameof(value));
        var dest = writer.GetSpan(byteSpan.Length);
        byteSpan.CopyTo(dest);
        writer.Advance(byteSpan.Length);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public override ReadOnlyMemory<T> Deserialize(in ReadOnlySequence<byte> buffer, ref RpcGeneratedCollectionBudget budget)
        => new(BlitArrayCodec<T>.DeserializeRequired(buffer, ref budget));
}

internal sealed class BlitImmutableArrayCodec<T> : BuiltInCollectionCodec<ImmutableArray<T>> where T : unmanaged
{
    internal static readonly BlitImmutableArrayCodec<T> Instance = new();

    static BlitImmutableArrayCodec()
    {
        if (RuntimeHelpers.IsReferenceOrContainsReferences<T>())
            throw new InvalidOperationException($"Type {typeof(T)} is not unmanaged.");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public override void Serialize(in ImmutableArray<T> value, IBufferWriter<byte> writer, ref RpcGeneratedCollectionBudget budget)
    {
        if (value.IsDefault)
        {
            Unsafe.WriteUnaligned(ref MemoryMarshal.GetReference(writer.GetSpan(4)), -1);
            writer.Advance(4);
            return;
        }

        var span = value.AsSpan();
        if (typeof(T) != typeof(byte)) budget.Charge(span.Length);

        // Header
        Unsafe.WriteUnaligned(ref MemoryMarshal.GetReference(writer.GetSpan(4)), span.Length);
        writer.Advance(4);

        if (span.Length <= 0) return;
        var byteSpan = MemoryMarshal.AsBytes(span);
        CodecHelpers.EnsureSerializablePayloadLength(byteSpan.Length, nameof(value));
        var dest = writer.GetSpan(byteSpan.Length);
        byteSpan.CopyTo(dest);
        writer.Advance(byteSpan.Length);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public override ImmutableArray<T> Deserialize(in ReadOnlySequence<byte> buffer, ref RpcGeneratedCollectionBudget budget)
    {
        var array = BlitArrayCodec<T>.Instance.Deserialize(buffer, ref budget);
        return array is null ? default : Unsafe.As<T[], ImmutableArray<T>>(ref array);
    }
}

internal sealed class DateTimeOffsetArrayCodec : BuiltInCollectionCodec<DateTimeOffset[]?>
{
    internal static readonly DateTimeOffsetArrayCodec Instance = new();

    public override void Serialize(in DateTimeOffset[]? value, IBufferWriter<byte> writer, ref RpcGeneratedCollectionBudget budget)
    {
        budget.Charge(value?.Length ?? 0);
        CodecHelpers.WriteInt32(writer, value?.Length ?? -1);
        if (value is not null)
            CodecHelpers.WriteDateTimeOffsetBlitPayload(value, writer);
    }

    public override DateTimeOffset[]? Deserialize(in ReadOnlySequence<byte> buffer, ref RpcGeneratedCollectionBudget budget)
        => CodecHelpers.ReadDateTimeOffsetCollection(buffer, ref budget);
}

internal sealed class DateTimeOffsetListCodec : BuiltInCollectionCodec<List<DateTimeOffset>?>
{
    internal static readonly DateTimeOffsetListCodec Instance = new();

    public override void Serialize(in List<DateTimeOffset>? value, IBufferWriter<byte> writer, ref RpcGeneratedCollectionBudget budget)
    {
        budget.Charge(value?.Count ?? 0);
        CodecHelpers.WriteInt32(writer, value?.Count ?? -1);
        if (value is not null)
            CodecHelpers.WriteDateTimeOffsetBlitPayload(CollectionsMarshal.AsSpan(value), writer);
    }

    public override List<DateTimeOffset>? Deserialize(in ReadOnlySequence<byte> buffer, ref RpcGeneratedCollectionBudget budget)
        => CodecHelpers.ReadDateTimeOffsetList(buffer, ref budget);
}

internal sealed class DateTimeOffsetMemoryCodec : BuiltInCollectionCodec<Memory<DateTimeOffset>>
{
    internal static readonly DateTimeOffsetMemoryCodec Instance = new();

    public override void Serialize(in Memory<DateTimeOffset> value, IBufferWriter<byte> writer, ref RpcGeneratedCollectionBudget budget)
    {
        budget.Charge(value.Length);
        CodecHelpers.WriteInt32(writer, value.Length);
        CodecHelpers.WriteDateTimeOffsetBlitPayload(value.Span, writer);
    }

    public override Memory<DateTimeOffset> Deserialize(in ReadOnlySequence<byte> buffer, ref RpcGeneratedCollectionBudget budget)
        => CodecHelpers.ReadRequiredDateTimeOffsetCollection(buffer, ref budget).AsMemory();
}

internal sealed class DateTimeOffsetReadOnlyMemoryCodec : BuiltInCollectionCodec<ReadOnlyMemory<DateTimeOffset>>
{
    internal static readonly DateTimeOffsetReadOnlyMemoryCodec Instance = new();

    public override void Serialize(in ReadOnlyMemory<DateTimeOffset> value, IBufferWriter<byte> writer, ref RpcGeneratedCollectionBudget budget)
    {
        budget.Charge(value.Length);
        CodecHelpers.WriteInt32(writer, value.Length);
        CodecHelpers.WriteDateTimeOffsetBlitPayload(value.Span, writer);
    }

    public override ReadOnlyMemory<DateTimeOffset> Deserialize(in ReadOnlySequence<byte> buffer, ref RpcGeneratedCollectionBudget budget)
        => CodecHelpers.ReadRequiredDateTimeOffsetCollection(buffer, ref budget);
}

internal sealed class DateTimeOffsetImmutableArrayCodec : BuiltInCollectionCodec<ImmutableArray<DateTimeOffset>>
{
    internal static readonly DateTimeOffsetImmutableArrayCodec Instance = new();

    public override void Serialize(in ImmutableArray<DateTimeOffset> value, IBufferWriter<byte> writer, ref RpcGeneratedCollectionBudget budget)
    {
        budget.Charge(value.IsDefault ? 0 : value.Length);
        CodecHelpers.WriteInt32(writer, value.IsDefault ? -1 : value.Length);
        if (!value.IsDefault)
            CodecHelpers.WriteDateTimeOffsetBlitPayload(value.AsSpan(), writer);
    }

    public override ImmutableArray<DateTimeOffset> Deserialize(in ReadOnlySequence<byte> buffer, ref RpcGeneratedCollectionBudget budget)
    {
        var array = CodecHelpers.ReadDateTimeOffsetCollection(buffer, ref budget);
        // This freshly decoded array has no mutable owner outside this call.
        return ImmutableCollectionsMarshal.AsImmutableArray(array);
    }
}
