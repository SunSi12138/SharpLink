using System.Text.Json;
using K = SharpLink.Schema.SchemaTypeKind;

namespace SharpLink.Schema;

public static partial class StreamingJsonSharpPackTranscoder
{
    private static void WriteComposite(ref Utf8JsonReader r, IReadOnlyList<SchemaTypeDescriptor> types,
        SchemaTypeDescriptor t, IBufferWriter<byte> output)
    {
        var fields = t.Fields!;
        var isNull = r.TokenType == JsonTokenType.Null;
        if (t.Kind == K.Struct)
        {
            Byte(output, isNull ? byte.MaxValue : (byte)fields.Count);
            if (isNull) return;
        }
        if (t.Kind == K.GeneratedClass)
        {
            Byte(output, isNull ? (byte)0 : (byte)1);
            if (isNull) return;
        }

        var positional = r.TokenType == JsonTokenType.StartArray;
        if (!positional && r.TokenType != JsonTokenType.StartObject)
            throw Invalid($"Expected an object or positional array for '{t.Name}'.");

        // Parameter positions describe the public method. The stub groups inline values ahead
        // of length-delimited arguments. JSON object properties may arrive in any order.
        // Ordered positional objects stream directly. Otherwise retain only one scratch buffer
        // for the object and the byte range of each slot, including zero-length values.
        var scratch = !positional || t.Kind == K.Arguments ? new ArrayBufferWriter<byte>() : null;
        Span<int> slots = fields.Count <= 32 ? stackalloc int[fields.Count * 2] : new int[checked(fields.Count * 2)];
        slots.Fill(-1);
        for (var i = 0; i < fields.Count; i++)
        {
            if (!r.Read() || r.TokenType is JsonTokenType.EndArray or JsonTokenType.EndObject)
                throw Invalid($"Missing required field of '{t.Name}'.");
            var slot = i;
            if (!positional)
            {
                slot = FindSlot(ref r, fields);
                if (slot < 0 || slots[2 * slot] >= 0)
                    throw Invalid($"Unknown or duplicate field of '{t.Name}'.");
                if (!r.Read()) throw Invalid("Missing field value.");
            }

            IBufferWriter<byte> buffer = scratch ?? output;
            slots[2 * slot] = scratch?.WrittenCount ?? 0;
            var field = fields[slot];
            if (t.Kind is K.GeneratedClass or K.GeneratedStruct)
                WriteTagged(ref r, types, field, buffer);
            else
            {
                if (r.TokenType == JsonTokenType.Null && !field.IsNullable && !NullableKind(types[field.TypeIndex].Kind))
                    throw Invalid($"Field '{field.Name}' cannot be null.");
                Encode(ref r, types, field.TypeIndex, buffer);
            }
            slots[2 * slot + 1] = scratch?.WrittenCount ?? 0;
        }
        if (!r.Read() || r.TokenType != (positional ? JsonTokenType.EndArray : JsonTokenType.EndObject))
            throw Invalid($"Unexpected extra field of '{t.Name}'.");

        for (var pass = 0; scratch is not null && pass < (t.Kind == K.Arguments ? 2 : 1); pass++)
        {
            foreach (var field in fields)
            {
                var framed = t.Kind == K.Arguments && field.IsLengthDelimited;
                if (framed != (pass == 1)) continue;
                var i = 2 * field.Slot;
                var data = scratch.WrittenSpan[slots[i]..slots[i + 1]];
                if (framed) Int32(output, data.Length);
                output.Write(data);
            }
        }
        if (t.Kind is K.GeneratedClass or K.GeneratedStruct)
            RpcGeneratedCodecWire.WriteObjectEnd(output);
    }

    private static int FindSlot(ref Utf8JsonReader r, IReadOnlyList<SchemaFieldDescriptor> fields)
    {
        if (r.TokenType != JsonTokenType.PropertyName) return -1;
        foreach (var field in fields)
            if (r.ValueTextEquals(field.Name)) return field.Slot;
        return -1;
    }

    private static void ReadComposite(ref Input input, IReadOnlyList<SchemaTypeDescriptor> types,
        SchemaTypeDescriptor t, Utf8JsonWriter w, bool nullable)
    {
        var fields = t.Fields!;
        if (t.Kind == K.Struct)
        {
            var count = input.Byte();
            if (count == byte.MaxValue) { WriteNull(w, nullable); return; }
            if (count != fields.Count) throw Violation("SharpPack object field count does not match the schema.");
        }
        if (t.Kind == K.GeneratedClass && !input.Marker()) { WriteNull(w, nullable); return; }

        w.WriteStartObject();
        for (var pass = 0; pass < (t.Kind == K.Arguments ? 2 : 1); pass++)
        {
            foreach (var f in fields)
            {
                var framed = t.Kind == K.Arguments && f.IsLengthDelimited;
                if (framed != (pass == 1)) continue;
                w.WritePropertyName(f.Name);
                if (t.Kind is K.GeneratedClass or K.GeneratedStruct)
                    ReadTagged(ref input, types, f, w);
                else
                    ReadItem(ref input, types, f.TypeIndex, framed, w, f.IsNullable);
            }
        }
        if (t.Kind is K.GeneratedClass or K.GeneratedStruct && input.VarUInt32() != 0)
            throw Violation("Expected a tagged object terminator.");
        w.WriteEndObject();
    }

    private static bool NullableKind(K kind) => kind is K.Nullable or K.GeneratedNullable or K.BuiltInNullable;

    private static RpcGeneratedWireType TaggedWire(IReadOnlyList<SchemaTypeDescriptor> types,
        SchemaFieldDescriptor f, out int index, out bool allowNull)
    {
        index = f.TypeIndex;
        allowNull = false;
        if (f.IsLengthDelimited) return RpcGeneratedWireType.LengthDelimited;
        var t = types[index];
        if (t.Kind == K.GeneratedString)
        {
            allowNull = f.IsNullable;
            return RpcGeneratedWireType.LengthDelimited;
        }
        if (NullableKind(t.Kind))
        {
            allowNull = true;
            index = t.ElementTypeIndex;
        }
        return SharpLinkSchemaValidator.FixedSize(types, index) switch
        {
            1 => RpcGeneratedWireType.Fixed1,
            2 => RpcGeneratedWireType.Fixed2,
            4 => RpcGeneratedWireType.Fixed4,
            8 => RpcGeneratedWireType.Fixed8,
            16 => RpcGeneratedWireType.Fixed16,
            _ => throw Violation($"Missing length delimiter for '{f.Name}'.")
        };
    }

    private static void WriteTagged(ref Utf8JsonReader r, IReadOnlyList<SchemaTypeDescriptor> types,
        SchemaFieldDescriptor f, IBufferWriter<byte> output)
    {
        var wire = TaggedWire(types, f, out var index, out var allowNull);
        if (r.TokenType == JsonTokenType.Null)
        {
            if (allowNull)
            {
                RpcGeneratedCodecWire.WriteFieldKey(output, f.FieldId, RpcGeneratedWireType.Null);
                return;
            }
            if (!f.IsNullable && !NullableKind(types[index].Kind))
                throw Invalid($"Field '{f.Name}' cannot be null.");
        }
        RpcGeneratedCodecWire.WriteFieldKey(output, f.FieldId, wire);
        WriteItem(ref r, types, index, f.IsLengthDelimited, output);
    }

    private static void ReadTagged(ref Input input, IReadOnlyList<SchemaTypeDescriptor> types,
        SchemaFieldDescriptor f, Utf8JsonWriter w)
    {
        var key = input.VarUInt32();
        if ((key >> 3) != f.FieldId) throw Violation($"Unexpected field ID for '{f.Name}'.");
        var wire = (RpcGeneratedWireType)(key & 7);
        var expected = TaggedWire(types, f, out var index, out var allowNull);
        if (allowNull && wire == RpcGeneratedWireType.Null)
        {
            w.WriteNullValue();
            return;
        }
        if (wire != expected) throw Violation($"Unexpected wire type for '{f.Name}'.");
        // An inline string with a non-null key must carry a nonnegative length.
        ReadItem(ref input, types, index, f.IsLengthDelimited, w, f.IsLengthDelimited && f.IsNullable);
    }

    private static void WriteCollection(ref Utf8JsonReader r, IReadOnlyList<SchemaTypeDescriptor> types,
        SchemaTypeDescriptor t, IBufferWriter<byte> output)
    {
        var map = t.Kind is K.Map or K.GeneratedMap;
        var framed = t.Kind is K.GeneratedArray or K.GeneratedMap;
        if (r.TokenType == JsonTokenType.Null)
        {
            if (framed) RpcGeneratedCodecWire.WriteCollectionCount(output, 0, true);
            else Int32(output, -1);
            return;
        }
        if (r.TokenType != (map ? JsonTokenType.StartObject : JsonTokenType.StartArray))
            throw Invalid($"Wrong JSON collection shape for '{t.Name}'.");
        var items = new ArrayBufferWriter<byte>();
        var keys = map ? new HashSet<string>(StringComparer.Ordinal) : null;
        var count = 0;
        while (r.Read() && r.TokenType != (map ? JsonTokenType.EndObject : JsonTokenType.EndArray))
        {
            Charge(1);
            count++;
            if (map)
            {
                CheckLength(r.ValueSpan.Length);
                var key = r.GetString()!;
                if (!keys!.Add(key)) throw Invalid("Duplicate map key.");
                WriteItem(ref r, types, t.KeyTypeIndex, framed, items);
                if (!r.Read()) throw Invalid("Missing map value.");
            }
            if (r.TokenType == JsonTokenType.Null && !t.ElementNullable && !NullableKind(types[t.ElementTypeIndex].Kind))
                throw Invalid($"Null element of '{t.Name}'.");
            WriteItem(ref r, types, t.ElementTypeIndex, framed, items);
        }
        if (framed) RpcGeneratedCodecWire.WriteCollectionCount(output, count, false);
        else Int32(output, count);
        output.Write(items.WrittenSpan);
    }

    private static void ReadCollection(ref Input input, IReadOnlyList<SchemaTypeDescriptor> types,
        int index, Utf8JsonWriter w, bool nullable)
    {
        var t = types[index];
        var map = t.Kind is K.Map or K.GeneratedMap;
        var shape = new WireShape(types, index);
        var framed = shape.FramesItems;
        var count = framed ? (long)input.VarUInt32() - 1 : input.Int32();
        if (count == -1) { WriteAbsentCollection(w, types, index, nullable); return; }
        if (count < 0 || count > RpcGeneratedCodecWire.MaximumCollectionItems ||
            count > input.Remaining / shape.MinimumItemBytes)
            throw Violation("Invalid collection item count.");
        Charge((int)count);

        var keys = map ? new HashSet<string>(StringComparer.Ordinal) : null;
        if (map) w.WriteStartObject();
        else w.WriteStartArray();
        for (var i = 0; i < count; i++)
        {
            if (map)
            {
                var keyKind = types[t.KeyTypeIndex].Kind;
                string? key;
                if (framed)
                {
                    var data = new Input(input.Take(input.Int32()));
                    key = data.String(keyKind);
                    data.Finish();
                }
                else key = input.String(keyKind);
                if (key is null || !keys!.Add(key)) throw Violation("Null or duplicate map key.");
                w.WritePropertyName(key);
            }
            ReadItem(ref input, types, t.ElementTypeIndex, framed, w, t.ElementNullable);
        }
        if (map) w.WriteEndObject();
        else w.WriteEndArray();
    }

    private static void WriteItem(ref Utf8JsonReader r, IReadOnlyList<SchemaTypeDescriptor> types,
        int index, bool framed, IBufferWriter<byte> output)
    {
        if (!framed)
        {
            Encode(ref r, types, index, output);
            return;
        }
        var item = new ArrayBufferWriter<byte>();
        Encode(ref r, types, index, item);
        CheckLength(item.WrittenCount);
        Int32(output, item.WrittenCount);
        output.Write(item.WrittenSpan);
    }

    private static void ReadItem(ref Input input, IReadOnlyList<SchemaTypeDescriptor> types,
        int index, bool framed, Utf8JsonWriter w, bool nullable)
    {
        if (!framed)
        {
            Decode(ref input, types, index, w, nullable);
            return;
        }
        var item = new Input(input.Take(input.Int32()));
        Decode(ref item, types, index, w, nullable);
        item.Finish();
    }
}
