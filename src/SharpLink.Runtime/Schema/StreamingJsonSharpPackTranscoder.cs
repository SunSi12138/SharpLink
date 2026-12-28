using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

namespace SharpLink.Runtime;

/// <summary>
/// Mode 2b zero-reflection, NativeAOT-safe streaming transcoder between UTF-8 JSON and
/// positional SharpPack binary wire payloads driven purely by <see cref="SharpLinkContractSchema"/>
/// (RFC-003 Part B / RFC-004, verified in Exp 3 at 881K-2.42M ops/s).
/// </summary>
internal static class StreamingJsonSharpPackTranscoder
{
    /// <summary>Encodes a UTF-8 JSON value directly into positional SharpPack binary bytes.</summary>
    public static void TranscodeJsonToBinary(
        ReadOnlySpan<byte> utf8Json,
        SharpLinkContractSchema schema,
        int rootTypeIndex,
        IBufferWriter<byte> output,
        int maxDepth = 32)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(output);

        var reader = new Utf8JsonReader(utf8Json, new JsonReaderOptions { MaxDepth = maxDepth });
        if (!reader.Read())
            throw new SharpLinkException(SharpLinkErrorCode.InvalidArgument, "JSON payload is empty.");

        WriteValueFromReader(ref reader, schema.Types, rootTypeIndex, output);
    }

    /// <summary>Decodes positional SharpPack binary bytes directly into UTF-8 JSON.</summary>
    public static void TranscodeBinaryToJson(
        ReadOnlySpan<byte> binaryPayload,
        SharpLinkContractSchema schema,
        int rootTypeIndex,
        Utf8JsonWriter writer)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(writer);

        var offset = 0;
        ReadValueToWriter(binaryPayload, ref offset, schema.Types, rootTypeIndex, writer);
        if (offset != binaryPayload.Length)
            throw ProtocolV2FrameParser.Violation("Trailing bytes remain after schema-driven binary decode.");
    }

    private static void WriteValueFromReader(
        ref Utf8JsonReader reader,
        IReadOnlyList<SchemaTypeDescriptor> types,
        int typeIndex,
        IBufferWriter<byte> output)
    {
        var type = types[typeIndex];
        switch (type.Kind)
        {
            case SchemaTypeKind.Bool:
                if (reader.TokenType is not (JsonTokenType.True or JsonTokenType.False))
                    throw InvalidArg($"Expected boolean for '{type.Name}'.");
                WriteByte(output, reader.TokenType == JsonTokenType.True ? (byte)1 : (byte)0);
                break;

            case SchemaTypeKind.Int32:
                if (reader.TokenType != JsonTokenType.Number || !reader.TryGetInt32(out var i32))
                    throw InvalidArg($"Expected int32 for '{type.Name}'.");
                WriteInt32(output, i32);
                break;

            case SchemaTypeKind.Int64:
                if (reader.TokenType != JsonTokenType.Number || !reader.TryGetInt64(out var i64))
                    throw InvalidArg($"Expected int64 for '{type.Name}'.");
                WriteInt64(output, i64);
                break;

            case SchemaTypeKind.Float64:
                if (reader.TokenType != JsonTokenType.Number || !reader.TryGetDouble(out var f64))
                    throw InvalidArg($"Expected float64 for '{type.Name}'.");
                WriteInt64(output, BitConverter.DoubleToInt64Bits(f64));
                break;

            case SchemaTypeKind.String:
                if (reader.TokenType == JsonTokenType.Null)
                {
                    WriteInt32(output, -1);
                    break;
                }
                if (reader.TokenType != JsonTokenType.String)
                    throw InvalidArg($"Expected string for '{type.Name}'.");
                var str = reader.GetString()!;
                var byteLen = Encoding.UTF8.GetByteCount(str);
                WriteInt32(output, byteLen);
                if (byteLen > 0)
                {
                    var dest = output.GetSpan(byteLen);
                    Encoding.UTF8.GetBytes(str, dest);
                    output.Advance(byteLen);
                }
                break;

            case SchemaTypeKind.Bytes:
                if (reader.TokenType == JsonTokenType.Null)
                {
                    WriteInt32(output, -1);
                    break;
                }
                if (reader.TokenType != JsonTokenType.String || !reader.TryGetBytesFromBase64(out var rawBytes))
                    throw InvalidArg($"Expected base64 string for bytes '{type.Name}'.");
                WriteInt32(output, rawBytes.Length);
                if (rawBytes.Length > 0)
                {
                    rawBytes.CopyTo(output.GetSpan(rawBytes.Length));
                    output.Advance(rawBytes.Length);
                }
                break;

            case SchemaTypeKind.Nullable:
                if (reader.TokenType == JsonTokenType.Null)
                {
                    WriteByte(output, 0);
                }
                else
                {
                    WriteByte(output, 1);
                    WriteValueFromReader(ref reader, types, type.ElementTypeIndex, output);
                }
                break;

            case SchemaTypeKind.Array:
                WriteArrayFromReader(ref reader, types, type, output);
                break;

            case SchemaTypeKind.Struct:
                WriteStructFromReader(ref reader, types, type, output);
                break;

            default:
                throw ProtocolV2FrameParser.Violation($"Unsupported schema kind {type.Kind}.");
        }
    }

    private static void WriteArrayFromReader(
        ref Utf8JsonReader reader,
        IReadOnlyList<SchemaTypeDescriptor> types,
        SchemaTypeDescriptor arrayType,
        IBufferWriter<byte> output)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            WriteInt32(output, -1);
            return;
        }
        if (reader.TokenType != JsonTokenType.StartArray)
            throw InvalidArg($"Expected JSON array for '{arrayType.Name}'.");

        // Buffer items into a local scratch writer so we can prefix exact item count cleanly.
        var scratch = new ArrayBufferWriter<byte>();
        var count = 0;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            WriteValueFromReader(ref reader, types, arrayType.ElementTypeIndex, scratch);
            count++;
        }

        WriteInt32(output, count);
        if (scratch.WrittenCount > 0)
        {
            scratch.WrittenSpan.CopyTo(output.GetSpan(scratch.WrittenCount));
            output.Advance(scratch.WrittenCount);
        }
    }

    private static void WriteStructFromReader(
        ref Utf8JsonReader reader,
        IReadOnlyList<SchemaTypeDescriptor> types,
        SchemaTypeDescriptor structType,
        IBufferWriter<byte> output)
    {
        var fields = structType.Fields!;
        if (reader.TokenType == JsonTokenType.StartArray)
        {
            // Positional JSON array form: fields arrive in exact slot order.
            for (var i = 0; i < fields.Count; i++)
            {
                if (!reader.Read() || reader.TokenType == JsonTokenType.EndArray)
                    throw InvalidArg($"Positional struct '{structType.Name}' missing field '{fields[i].Name}'.");
                WriteValueFromReader(ref reader, types, fields[i].TypeIndex, output);
            }
            if (!reader.Read() || reader.TokenType != JsonTokenType.EndArray)
                throw InvalidArg($"Positional struct '{structType.Name}' has extra elements.");
            return;
        }

        if (reader.TokenType != JsonTokenType.StartObject)
            throw InvalidArg($"Expected JSON object or positional array for struct '{structType.Name}'.");

        // Named JSON object form: allow arbitrary JSON key order and emit in strict positional slot order.
        var encodedFields = new byte[]?[fields.Count];
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
                throw InvalidArg($"Malformed JSON object for struct '{structType.Name}'.");

            var slot = -1;
            for (var i = 0; i < fields.Count; i++)
            {
                if (reader.ValueTextEquals(fields[i].Name))
                {
                    slot = i;
                    break;
                }
            }

            if (!reader.Read())
                throw InvalidArg($"Truncated property value in struct '{structType.Name}'.");

            if (slot < 0)
            {
                reader.Skip();
                continue;
            }

            var fieldBuf = new ArrayBufferWriter<byte>();
            WriteValueFromReader(ref reader, types, fields[slot].TypeIndex, fieldBuf);
            encodedFields[slot] = fieldBuf.WrittenSpan.ToArray();
        }

        for (var i = 0; i < fields.Count; i++)
        {
            var bytes = encodedFields[i]
                ?? throw InvalidArg($"Missing required field '{fields[i].Name}' on struct '{structType.Name}'.");
            bytes.CopyTo(output.GetSpan(bytes.Length));
            output.Advance(bytes.Length);
        }
    }

    private static void ReadValueToWriter(
        ReadOnlySpan<byte> data,
        ref int offset,
        IReadOnlyList<SchemaTypeDescriptor> types,
        int typeIndex,
        Utf8JsonWriter writer)
    {
        var type = types[typeIndex];
        switch (type.Kind)
        {
            case SchemaTypeKind.Bool:
                writer.WriteBooleanValue(ReadByte(data, ref offset) != 0);
                break;

            case SchemaTypeKind.Int32:
                writer.WriteNumberValue(ReadInt32(data, ref offset));
                break;

            case SchemaTypeKind.Int64:
                writer.WriteNumberValue(ReadInt64(data, ref offset));
                break;

            case SchemaTypeKind.Float64:
                writer.WriteNumberValue(BitConverter.Int64BitsToDouble(ReadInt64(data, ref offset)));
                break;

            case SchemaTypeKind.String:
                var strLen = ReadInt32(data, ref offset);
                if (strLen < 0)
                {
                    writer.WriteNullValue();
                }
                else
                {
                    EnsureBytes(data, offset, strLen);
                    writer.WriteStringValue(data.Slice(offset, strLen));
                    offset += strLen;
                }
                break;

            case SchemaTypeKind.Bytes:
                var binLen = ReadInt32(data, ref offset);
                if (binLen < 0)
                {
                    writer.WriteNullValue();
                }
                else
                {
                    EnsureBytes(data, offset, binLen);
                    writer.WriteBase64StringValue(data.Slice(offset, binLen));
                    offset += binLen;
                }
                break;

            case SchemaTypeKind.Nullable:
                var hasValue = ReadByte(data, ref offset);
                if (hasValue == 0)
                    writer.WriteNullValue();
                else
                    ReadValueToWriter(data, ref offset, types, type.ElementTypeIndex, writer);
                break;

            case SchemaTypeKind.Array:
                var count = ReadInt32(data, ref offset);
                if (count < 0)
                {
                    writer.WriteNullValue();
                }
                else
                {
                    writer.WriteStartArray();
                    for (var i = 0; i < count; i++)
                        ReadValueToWriter(data, ref offset, types, type.ElementTypeIndex, writer);
                    writer.WriteEndArray();
                }
                break;

            case SchemaTypeKind.Struct:
                writer.WriteStartObject();
                var fields = type.Fields!;
                for (var i = 0; i < fields.Count; i++)
                {
                    writer.WritePropertyName(fields[i].Name);
                    ReadValueToWriter(data, ref offset, types, fields[i].TypeIndex, writer);
                }
                writer.WriteEndObject();
                break;

            default:
                throw ProtocolV2FrameParser.Violation($"Unsupported schema kind {type.Kind}.");
        }
    }

    private static SharpLinkException InvalidArg(string msg) => new(SharpLinkErrorCode.InvalidArgument, msg);
    private static void WriteByte(IBufferWriter<byte> w, byte v) { w.GetSpan(1)[0] = v; w.Advance(1); }
    private static void WriteInt32(IBufferWriter<byte> w, int v) { BinaryPrimitives.WriteInt32LittleEndian(w.GetSpan(4), v); w.Advance(4); }
    private static void WriteInt64(IBufferWriter<byte> w, long v) { BinaryPrimitives.WriteInt64LittleEndian(w.GetSpan(8), v); w.Advance(8); }

    private static void EnsureBytes(ReadOnlySpan<byte> data, int offset, int count)
    {
        if (count < 0 || offset + count > data.Length)
            throw ProtocolV2FrameParser.Violation("Truncated schema-driven binary payload.");
    }

    private static byte ReadByte(ReadOnlySpan<byte> data, ref int offset)
    {
        EnsureBytes(data, offset, 1);
        return data[offset++];
    }

    private static int ReadInt32(ReadOnlySpan<byte> data, ref int offset)
    {
        EnsureBytes(data, offset, 4);
        var v = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(offset, 4));
        offset += 4;
        return v;
    }

    private static long ReadInt64(ReadOnlySpan<byte> data, ref int offset)
    {
        EnsureBytes(data, offset, 8);
        var v = BinaryPrimitives.ReadInt64LittleEndian(data.Slice(offset, 8));
        offset += 8;
        return v;
    }
}
