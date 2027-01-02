using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using K = SharpLink.Schema.SchemaTypeKind;

namespace SharpLink.Schema;

/// <summary>Transcodes one typed JSON value to or from the declared SharpPack or generated RPC wire layout.</summary>
public static partial class StreamingJsonSharpPackTranscoder
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly UnicodeEncoding Utf16 = new(false, false, true);

    // A synchronous root operation owns one expansion counter across every
    // nested object and framed slice. Restore the caller on writer re-entry.
    [ThreadStatic] private static int _itemsRemaining;

    private readonly struct ExpansionBudget : IDisposable
    {
        private readonly int _saved;
        public ExpansionBudget()
        {
            _saved = _itemsRemaining;
            _itemsRemaining = RpcGeneratedCodecWire.MaximumCollectionItems;
        }

        public void Dispose() => _itemsRemaining = _saved;
    }

    private static void Charge(int count)
    {
        if ((uint)count > (uint)_itemsRemaining)
            throw new SharpLinkException(SharpLinkErrorCode.ResourceExhausted, "Collection expansion budget exceeded.");
        _itemsRemaining -= count;
    }

    private static void CheckLength(int length)
    {
        if (length > RpcGeneratedCodecWire.MaximumStringPayloadBytes)
            throw new SharpLinkException(SharpLinkErrorCode.ResourceExhausted, "Scalar or frame exceeds the payload limit.");
    }

    /// <summary>Encodes UTF-8 JSON. Composite values accept named properties or a positional array.</summary>
    public static void TranscodeJsonToBinary(
        ReadOnlySpan<byte> utf8Json, SharpLinkContractSchema schema, int rootTypeIndex,
        IBufferWriter<byte> output, int maxDepth = 32)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxDepth);
        var types = Types(schema, rootTypeIndex);
        using var budget = new ExpansionBudget();
        try
        {
            var reader = new Utf8JsonReader(utf8Json, new JsonReaderOptions { MaxDepth = maxDepth });
            if (!reader.Read()) throw Invalid("Expected a JSON value.");
            Encode(ref reader, types, rootTypeIndex, output);
            if (reader.Read()) throw Invalid("Trailing JSON data.");
        }
        catch (Exception error) when (error is JsonException or FormatException or OverflowException or
            InvalidOperationException or EncoderFallbackException or DecoderFallbackException)
        {
            throw new SharpLinkException(SharpLinkErrorCode.InvalidArgument, "JSON does not match the schema.", error);
        }
    }

    /// <summary>Writes one JSON value and requires exact consumption of the supplied binary payload.</summary>
    public static void TranscodeBinaryToJson(
        ReadOnlySpan<byte> binaryPayload, SharpLinkContractSchema schema, int rootTypeIndex, Utf8JsonWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        var types = Types(schema, rootTypeIndex);
        using var budget = new ExpansionBudget();
        try
        {
            var input = new Input(binaryPayload);
            Decode(ref input, types, rootTypeIndex, writer);
            input.Finish();
        }
        catch (DecoderFallbackException error)
        {
            throw new SharpLinkException(SharpLinkErrorCode.ProtocolViolation, "Invalid encoded string.", error);
        }
    }

    private static IReadOnlyList<SchemaTypeDescriptor> Types(SharpLinkContractSchema schema, int index)
    {
        ArgumentNullException.ThrowIfNull(schema);
        if (schema.Types is not SharpLinkSchemaCodec.ValidatedTypeTable)
            SharpLinkSchemaValidator.ValidateGraph(schema, SharpLinkSchemaValidator.Defaults);
        if ((uint)index >= (uint)schema.Types.Count)
            throw Violation("Invalid schema root type index.");
        return schema.Types;
    }

    private static void Encode(ref Utf8JsonReader r, IReadOnlyList<SchemaTypeDescriptor> types, int index, IBufferWriter<byte> output)
    {
        var t = types[index];
        var isNull = r.TokenType == JsonTokenType.Null;
        if ((isNull || r.TokenType == JsonTokenType.StartObject) && IsImmutableArray(types, index))
        {
            // Keep null available to an enclosing Nullable<ImmutableArray<T>>.
            if (isNull || !r.Read() || r.TokenType != JsonTokenType.PropertyName || !r.ValueTextEquals("$default"u8) ||
                !r.Read() || r.TokenType != JsonTokenType.True || !r.Read() || r.TokenType != JsonTokenType.EndObject)
                throw Invalid("Expected an immutable array value or an exact default marker.");
            if (t.Kind == K.GeneratedArray) RpcGeneratedCodecWire.WriteCollectionCount(output, 0, true);
            else Int32(output, -1);
            return;
        }
        switch (t.Kind)
        {
            case K.Bool: Byte(output, r.GetBoolean() ? (byte)1 : (byte)0); break;
            case K.Int8: Byte(output, unchecked((byte)r.GetSByte())); break;
            case K.UInt8: Byte(output, r.GetByte()); break;
            case K.Int16: Int16(output, r.GetInt16()); break;
            case K.UInt16: Int16(output, unchecked((short)r.GetUInt16())); break;
            case K.Int32: Int32(output, r.GetInt32()); break;
            case K.UInt32: Int32(output, unchecked((int)r.GetUInt32())); break;
            case K.Int64: Int64(output, r.GetInt64()); break;
            case K.UInt64: Int64(output, unchecked((long)r.GetUInt64())); break;
            case K.Enum: Encode(ref r, types, t.ElementTypeIndex, output); break;
            case K.Float32:
                var single = r.GetSingle();
                if (!float.IsFinite(single)) throw Invalid("Expected finite float32.");
                Int32(output, BitConverter.SingleToInt32Bits(single));
                break;
            case K.Float64:
                var number = r.GetDouble();
                if (!double.IsFinite(number)) throw Invalid("Expected finite float64.");
                Int64(output, BitConverter.DoubleToInt64Bits(number));
                break;
            case K.Timestamp:
            case K.DotNetDateTime:
                var date = r.GetDateTime();
                if (date.Kind == DateTimeKind.Local || (t.Kind == K.Timestamp && date.Kind != DateTimeKind.Utc))
                    throw Invalid("Use UTC timestamps with a Z suffix.");
                var flags = t.Kind == K.DotNetDateTime && date.Kind == DateTimeKind.Utc ? 1L << 62 : 0;
                Int64(output, date.Ticks | flags);
                break;
            case K.Uuid:
            case K.DotNetGuid:
                r.GetGuid().TryWriteBytes(output.GetSpan(16), t.Kind == K.Uuid, out _);
                output.Advance(16);
                break;
            case K.String when r.TokenType is JsonTokenType.String or JsonTokenType.PropertyName && !r.ValueIsEscaped:
                var utf8 = r.ValueSpan;
                CheckLength(utf8.Length);
                if (utf8.IsEmpty) Int32(output, 0);
                else
                {
                    var chars = Utf8.GetCharCount(utf8);
                    Int32(output, ~utf8.Length);
                    Int32(output, chars);
                    output.Write(utf8);
                }
                break;
            case K.String:
            case K.GeneratedString:
                CheckLength(r.ValueSpan.Length);
                WriteString(output, r.GetString(), t.Kind);
                break;
            case K.Bytes:
                if (isNull) { Int32(output, -1); break; }
                if ((long)r.ValueSpan.Length > ((long)RpcGeneratedCodecWire.MaximumStringPayloadBytes + 2) / 3 * 4)
                    throw new SharpLinkException(SharpLinkErrorCode.ResourceExhausted, "Base64 value is too large.");
                var bytes = r.GetBytesFromBase64();
                CheckLength(bytes.Length);
                Int32(output, bytes.Length);
                output.Write(bytes);
                break;
            case K.Nullable:
            case K.GeneratedNullable:
            case K.BuiltInNullable:
                var shape = new WireShape(types, index);
                if (shape.IsTriStateBoolean)
                {
                    Byte(output, isNull ? byte.MaxValue : r.GetBoolean() ? (byte)1 : (byte)0);
                    break;
                }
                var width = shape.MarkerBytes + (isNull ? shape.AbsentPayloadBytes : 0);
                var header = output.GetSpan(width)[..width];
                header.Clear();
                if (!isNull) header[0] = 1;
                output.Advance(width);
                if (!isNull) Encode(ref r, types, t.ElementTypeIndex, output);
                break;
            case K.Array:
            case K.Map:
            case K.GeneratedArray:
            case K.GeneratedMap:
                WriteCollection(ref r, types, t, output);
                break;
            case K.Struct:
            case K.Arguments:
            case K.GeneratedClass:
            case K.GeneratedStruct:
                WriteComposite(ref r, types, t, output);
                break;
            default:
                throw Violation("Unsupported wire type.");
        }
    }

    private static bool IsImmutableArray(IReadOnlyList<SchemaTypeDescriptor> types, int index)
        => types is SharpLinkSchemaCodec.ValidatedTypeTable table
            ? table.IsImmutableArray(index)
            : ImmutableArraySchema.Matches(types, types[index]);

    private static void WriteAbsentCollection(Utf8JsonWriter writer, IReadOnlyList<SchemaTypeDescriptor> types,
        int index, bool nullable)
    {
        if (!IsImmutableArray(types, index))
        {
            WriteNull(writer, nullable);
            return;
        }
        writer.WriteStartObject();
        writer.WriteBoolean("$default"u8, true);
        writer.WriteEndObject();
    }

    private static void WriteNull(Utf8JsonWriter writer, bool allowed)
    {
        if (!allowed) throw Violation("Unexpected null in a non-nullable field or collection item.");
        writer.WriteNullValue();
    }

    private static void Decode(ref Input input, IReadOnlyList<SchemaTypeDescriptor> types, int index,
        Utf8JsonWriter w, bool nullable = true)
    {
        var t = types[index];
        switch (t.Kind)
        {
            case K.Bool: w.WriteBooleanValue(input.Marker()); break;
            case K.Int8: w.WriteNumberValue(unchecked((sbyte)input.Byte())); break;
            case K.UInt8: w.WriteNumberValue(input.Byte()); break;
            case K.Int16: w.WriteNumberValue(BinaryPrimitives.ReadInt16LittleEndian(input.Take(2))); break;
            case K.UInt16: w.WriteNumberValue(BinaryPrimitives.ReadUInt16LittleEndian(input.Take(2))); break;
            case K.Int32: w.WriteNumberValue(input.Int32()); break;
            case K.UInt32: w.WriteNumberValue(unchecked((uint)input.Int32())); break;
            case K.Int64: w.WriteNumberValue(input.Int64()); break;
            case K.UInt64: w.WriteNumberValue(unchecked((ulong)input.Int64())); break;
            case K.Enum: Decode(ref input, types, t.ElementTypeIndex, w); break;
            case K.Float32:
                var single = BitConverter.Int32BitsToSingle(input.Int32());
                if (!float.IsFinite(single)) throw Violation("Nonfinite float32.");
                w.WriteNumberValue(single);
                break;
            case K.Float64:
                var number = BitConverter.Int64BitsToDouble(input.Int64());
                if (!double.IsFinite(number)) throw Violation("Nonfinite float64.");
                w.WriteNumberValue(number);
                break;
            case K.Timestamp:
            case K.DotNetDateTime:
                var raw = input.Int64();
                var utc = t.Kind == K.Timestamp || (raw & (1L << 62)) != 0;
                var ticks = t.Kind == K.Timestamp ? raw : raw & ~(1L << 62);
                if ((ulong)ticks > (ulong)DateTime.MaxValue.Ticks) throw Violation("Invalid or local timestamp.");
                w.WriteStringValue(new DateTime(ticks, utc ? DateTimeKind.Utc : DateTimeKind.Unspecified));
                break;
            case K.Uuid:
            case K.DotNetGuid:
                w.WriteStringValue(new Guid(input.Take(16), t.Kind == K.Uuid));
                break;
            case K.String:
            case K.GeneratedString:
                if (input.String(t.Kind) is { } text) w.WriteStringValue(text);
                else WriteNull(w, nullable);
                break;
            case K.Bytes:
                var length = input.Int32();
                if (length == -1) WriteAbsentCollection(w, types, index, nullable);
                else w.WriteBase64StringValue(input.Take(length));
                break;
            case K.Nullable:
            case K.GeneratedNullable:
            case K.BuiltInNullable:
                var shape = new WireShape(types, index);
                if (shape.IsTriStateBoolean)
                {
                    var value = input.Byte();
                    if (value == byte.MaxValue) w.WriteNullValue();
                    else if (value < 2) w.WriteBooleanValue(value == 1);
                    else throw Violation("Invalid nullable Boolean.");
                    break;
                }
                var present = input.Marker();
                if (input.Take(shape.MarkerBytes - 1).IndexOfAnyExcept((byte)0) >= 0)
                    throw Violation("Nonzero nullable alignment padding.");
                // The outer marker owns null. A default immutable array remains a distinct value.
                if (present) Decode(ref input, types, t.ElementTypeIndex, w, nullable: false);
                else
                {
                    if (input.Take(shape.AbsentPayloadBytes).IndexOfAnyExcept((byte)0) >= 0)
                        throw Violation("Nonzero payload in a null scalar slot.");
                    w.WriteNullValue();
                }
                break;
            case K.Array:
            case K.Map:
            case K.GeneratedArray:
            case K.GeneratedMap:
                ReadCollection(ref input, types, index, w, nullable);
                break;
            case K.Struct:
            case K.Arguments:
            case K.GeneratedClass:
            case K.GeneratedStruct:
                ReadComposite(ref input, types, t, w, nullable);
                break;
            default:
                throw Violation("Unsupported wire type.");
        }
    }

    private static void WriteString(IBufferWriter<byte> output, string? value, K kind)
    {
        if (value is null) { Int32(output, -1); return; }
        if (value.Length == 0) { Int32(output, 0); return; }
        Encoding encoding = kind == K.String ? Utf8 : Utf16;
        var length = encoding.GetByteCount(value);
        CheckLength(length);
        if (kind == K.String)
        {
            Int32(output, ~length);
            Int32(output, value.Length);
        }
        else Int32(output, length);
        encoding.GetBytes(value, output.GetSpan(length));
        output.Advance(length);
    }

    private static void Byte(IBufferWriter<byte> w, byte v) { w.GetSpan(1)[0] = v; w.Advance(1); }
    private static void Int16(IBufferWriter<byte> w, short v) { BinaryPrimitives.WriteInt16LittleEndian(w.GetSpan(2), v); w.Advance(2); }
    private static void Int32(IBufferWriter<byte> w, int v) { BinaryPrimitives.WriteInt32LittleEndian(w.GetSpan(4), v); w.Advance(4); }
    private static void Int64(IBufferWriter<byte> w, long v) { BinaryPrimitives.WriteInt64LittleEndian(w.GetSpan(8), v); w.Advance(8); }
    private static SharpLinkException Invalid(string message) => new(SharpLinkErrorCode.InvalidArgument, message);
    private static SharpLinkException Violation(string message) => new(SharpLinkErrorCode.ProtocolViolation, message);

    private ref struct Input(ReadOnlySpan<byte> bytes)
    {
        private ReadOnlySpan<byte> _data = bytes;

        internal int Remaining => _data.Length;

        internal ReadOnlySpan<byte> Take(int count)
        {
            if ((uint)count > (uint)_data.Length) throw Violation("Invalid length or truncated wire value.");
            CheckLength(count);
            var value = _data[..count];
            _data = _data[count..];
            return value;
        }

        internal byte Byte() => Take(1)[0];
        internal int Int32() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));
        internal long Int64() => BinaryPrimitives.ReadInt64LittleEndian(Take(8));
        internal bool Marker() => Byte() switch
        {
            0 => false,
            1 => true,
            _ => throw Violation("Invalid presence or Boolean marker.")
        };

        internal string? String(K kind)
        {
            var length = Int32();
            if (length == -1) return null;
            if (kind == K.GeneratedString) return Utf16.GetString(Take(length));
            if (length >= 0)
            {
                if (length > _data.Length / 2) throw Violation("Truncated UTF-16 string.");
                return Utf16.GetString(Take(length * 2));
            }
            var chars = Int32();
            var data = Take(~length);
            if ((uint)chars > (uint)data.Length || chars != Utf8.GetCharCount(data))
                throw Violation("Incorrect SharpPack string character count.");
            return Utf8.GetString(data);
        }

        internal uint VarUInt32()
        {
            uint value = 0;
            for (var shift = 0; shift <= 28; shift += 7)
            {
                var b = Byte();
                if (shift == 28 && b > 15) throw Violation("Invalid variable-length integer.");
                value |= (uint)(b & 127) << shift;
                if (b < 128)
                {
                    if (shift > 0 && b == 0) throw Violation("Overlong variable-length integer.");
                    return value;
                }
            }
            throw Violation("Missing variable-length integer terminator.");
        }

        internal void Finish()
        {
            if (!_data.IsEmpty) throw Violation("Trailing bytes after schema-driven binary decode.");
        }
    }
}
