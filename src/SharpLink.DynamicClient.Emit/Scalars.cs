using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text;
using SharpLink.Abstractions;
using SharpLink.Abstractions.Generated;
using Wire = SharpLink.Abstractions.Generated.RpcGeneratedCodecWire;

namespace SharpLink.DynamicClient.Emit;

internal static class Scalars
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly UnicodeEncoding Utf16 = new(false, false, true);

    internal static Codec Fixed<T>() where T : unmanaged
        => new Codec<T>(static (output, value) => Wire.WriteUnmanaged(output, value),
            Wire.ReadUnmanaged<T>, Wire.GetFixedWireType(Unsafe.SizeOf<T>()));

    internal static Codec Floating<T>() where T : unmanaged, System.Numerics.IFloatingPointIeee754<T>
        => new Codec<T>(static (output, value) =>
        {
            if (!T.IsFinite(value)) throw Codec.Invalid("Expected a finite floating-point value.");
            Wire.WriteUnmanaged(output, value);
        }, static (ref SequenceReader<byte> input) =>
        {
            var value = Wire.ReadUnmanaged<T>(ref input);
            return T.IsFinite(value) ? value : throw Wire.DataLoss("Nonfinite floating-point value.");
        }, Wire.GetFixedWireType(Unsafe.SizeOf<T>()));

    internal static Codec Timestamp() => new Codec<PortableTimestamp>(
        static (output, value) => Wire.WriteUnmanaged(output, value.Value.Ticks),
        static (ref SequenceReader<byte> input) =>
        {
            var ticks = Wire.ReadUnmanaged<long>(ref input);
            if ((ulong)ticks > (ulong)DateTime.MaxValue.Ticks) throw Wire.DataLoss("Invalid UTC ticks.");
            return new PortableTimestamp(new DateTime(ticks, DateTimeKind.Utc));
        }, RpcGeneratedWireType.Fixed8);

    internal static Codec Uuid() => new Codec<PortableUuid>(static (output, value) =>
    {
        value.Value.TryWriteBytes(output.GetSpan(16), true, out _);
        output.Advance(16);
    }, static (ref SequenceReader<byte> input) =>
    {
        Span<byte> bytes = stackalloc byte[16];
        if (!input.TryCopyTo(bytes)) throw Wire.DataLoss("Truncated UUID.");
        input.Advance(16);
        return new PortableUuid(new Guid(bytes, true));
    }, RpcGeneratedWireType.Fixed16);

    // GeneratedString stores CLR code units verbatim. Only its null marker
    // sits outside the generated DTO helpers. SharpPack text stays strict.
    internal static Codec Text(bool generated) => generated
        ? new Codec<string?>(static (output, value) =>
        {
            if (value is null) Wire.WriteUnmanaged(output, -1);
            else Wire.WriteString(output, value);
        }, static (ref SequenceReader<byte> input) =>
            input.IsNext([0xff, 0xff, 0xff, 0xff], advancePast: true) ? null : Wire.ReadString(ref input))
        : new Codec<string?>(WriteSharpPackString, ReadSharpPackString);

    private static void WriteSharpPackString(IBufferWriter<byte> output, string? value)
    {
        if (value is null) { Wire.WriteUnmanaged(output, -1); return; }
        if (value.Length == 0) { Wire.WriteUnmanaged(output, 0); return; }
        try
        {
            var length = Utf8.GetByteCount(value);
            CheckWrite(length);
            Wire.WriteUnmanaged(output, ~length);
            Wire.WriteUnmanaged(output, value.Length);
            Utf8.GetBytes(value, output.GetSpan(length));
            output.Advance(length);
        }
        catch (EncoderFallbackException) { throw Codec.Invalid("Invalid Unicode text."); }
    }

    private static string? ReadSharpPackString(ref SequenceReader<byte> input)
    {
        var length = Wire.ReadUnmanaged<int>(ref input);
        if (length == -1) return null;
        if (length == 0) return "";
        var utf8 = length < 0;
        var chars = utf8 ? Wire.ReadUnmanaged<int>(ref input) : -1;
        var size = utf8 ? ~length :
            length <= Wire.MaximumStringPayloadBytes / 2 ? length * 2 : throw Wire.DataLoss("String is too large.");
        var payload = Take(ref input, size);
        try
        {
            Encoding encoding = utf8 ? Utf8 : Utf16;
            if (utf8 && (uint)chars > (uint)size) throw Wire.DataLoss("Invalid SharpPack character count.");
            ReadOnlySpan<byte> bytes = payload.IsSingleSegment ? payload.FirstSpan : payload.ToArray();
            if (utf8 && chars != encoding.GetCharCount(bytes)) throw Wire.DataLoss("Invalid SharpPack character count.");
            return encoding.GetString(bytes);
        }
        catch (DecoderFallbackException) { throw Wire.DataLoss("Invalid encoded text."); }
    }

    internal static Codec Bytes() => new Codec<byte[]?>(static (output, value) =>
    {
        var length = value?.Length ?? -1;
        CheckWrite(length);
        Wire.WriteUnmanaged(output, length);
        if (value is not null) output.Write(value);
    }, static (ref SequenceReader<byte> input) =>
    {
        var length = Wire.ReadUnmanaged<int>(ref input);
        return length == -1 ? null : Take(ref input, length).ToArray();
    });

    private static void CheckWrite(int length)
    {
        if (length > Wire.MaximumStringPayloadBytes)
            throw new SharpLinkException(SharpLinkErrorCode.ResourceExhausted, "Payload is too large.");
    }

    private static ReadOnlySequence<byte> Take(ref SequenceReader<byte> input, int size)
    {
        if ((uint)size > Wire.MaximumStringPayloadBytes || size > input.Remaining)
            throw Wire.DataLoss("Invalid length or truncated scalar payload.");
        var payload = input.Sequence.Slice(input.Position, size);
        input.Advance(size);
        return payload;
    }
}
