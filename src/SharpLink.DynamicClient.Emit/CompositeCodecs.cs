using System.Buffers;
using SharpLink.Abstractions.Generated;
using K = SharpLink.Schema.SchemaTypeKind;
using Wire = SharpLink.Abstractions.Generated.RpcGeneratedCodecWire;

namespace SharpLink.DynamicClient.Emit;

/// <summary>
/// A present nullable immutable array. Null Items denotes default(ImmutableArray&lt;T&gt;).
/// An absent outer value is represented by null instead of this wrapper.
/// </summary>
public readonly record struct EmitImmutableArray(Array? Items);

internal sealed partial class Codec<T>
{
    internal override Codec Map(Codec key, bool framed, bool nullable)
    {
        var keys = new Edge<string?>((Codec<string?>)key, new(0, "", 0, IsLengthDelimited: framed));
        var values = new Edge<T>(this, new(0, "", 0, IsNullable: nullable, IsLengthDelimited: framed));
        return new Codec<Dictionary<string, T>?>(Encode, Decode);

        void Encode(IBufferWriter<byte> output, Dictionary<string, T>? map)
        {
            Charge(map?.Count ?? 0);
            if (framed) Wire.WriteCollectionCount(output, map?.Count ?? 0, map is null);
            else Wire.WriteUnmanaged(output, map?.Count ?? -1);
            if (map is null) return;
            // A caller-specified comparer can admit ordinal duplicates.
            var seen = map.Comparer == StringComparer.Ordinal || map.Comparer == EqualityComparer<string>.Default
                ? null : new HashSet<string>(StringComparer.Ordinal);
            foreach (var (name, value) in map)
            {
                if (seen is not null && !seen.Add(name)) throw Invalid("Duplicate map key.");
                keys.Write(output, name);
                values.Write(output, value);
            }
        }

        Dictionary<string, T>? Decode(ref SequenceReader<byte> input)
        {
            long start = input.Consumed;
            int count = framed ? Wire.ReadCollectionCount(ref input) : Wire.ReadUnmanaged<int>(ref input);
            if (framed) RequireCanonical((uint)(count + 1), input.Consumed - start);
            if (count == -1) return null;
            // Empty string, minimum one-byte value and (for generated maps) two lengths.
            if ((uint)count > Wire.MaximumCollectionItems || count > input.Remaining / (framed ? 13 : 5))
                throw Wire.DataLoss("Invalid map count.");
            Charge(count);
            var result = new Dictionary<string, T>(count, StringComparer.Ordinal);
            for (var i = 0; i < count; i++)
            {
                var name = keys.Read(ref input) ?? throw Wire.DataLoss("Null map key.");
                if (!result.TryAdd(name, values.Read(ref input))) throw Wire.DataLoss("Duplicate map key.");
            }
            return result;
        }
    }
}

internal static class OptionalCodecs
{
    internal static Codec Immutable<T>(Codec inner) where T : class
    {
        var array = (Codec<T?>)inner;
        return new Codec<EmitImmutableArray?>((output, value) =>
        {
            Wire.WritePresence(output, value.HasValue);
            if (value is { } present)
                array.Write(output, Codec<T?>.Cast(present.Items, true));
        }, (ref SequenceReader<byte> input) => Wire.ReadPresence(ref input)
            ? new EmitImmutableArray((Array?)(object?)array.Read(ref input)) : null)
        { Optional = true };
    }

    // Reference projections include locally emitted value DTOs. A present value
    // cannot encode a second null marker.
    internal static Codec Reference<T>(Codec inner) where T : class
    {
        var item = (Codec<T?>)inner;
        return new Codec<T?>((output, value) =>
        {
            Wire.WritePresence(output, value is not null);
            if (value is not null) item.Write(output, value);
        }, (ref SequenceReader<byte> input) =>
        {
            if (!Wire.ReadPresence(ref input)) return null;
            return item.Read(ref input) ?? throw Wire.DataLoss("Null payload in a present value.");
        })
        { Optional = true };
    }

    internal static Codec Scalar<T>(Codec inner, K kind) where T : struct
    {
        var item = (Codec<T>)inner;
        var width = item.WireType switch
        {
            RpcGeneratedWireType.Fixed1 => 1,
            RpcGeneratedWireType.Fixed2 => 2,
            RpcGeneratedWireType.Fixed4 => 4,
            RpcGeneratedWireType.Fixed8 => 8,
            RpcGeneratedWireType.Fixed16 => 16,
            _ => throw new NotSupportedException("Expected a fixed-width scalar.")
        };
        var prefix = kind == K.Nullable ? (width == 16 ? 4 : width) : 1;
        var absent = kind == K.GeneratedNullable ? 0 : width;
        var triState = kind == K.BuiltInNullable && typeof(T) == typeof(bool);
        return new Codec<T?>(Write, Read, item.WireType)
        {
            Optional = true,
            InlinePayload = new Codec<T?>((writer, value) => item.Write(writer, value!.Value),
                (ref SequenceReader<byte> reader) => item.Read(ref reader), item.WireType)
        };

        void Write(IBufferWriter<byte> output, T? value)
        {
            if (triState)
            {
                if (value.HasValue) item.Write(output, value.Value);
                else Wire.WriteUnmanaged(output, byte.MaxValue);
                return;
            }
            var size = prefix + (value.HasValue ? 0 : absent);
            var bytes = output.GetSpan(size)[..size];
            bytes.Clear();
            if (value.HasValue) bytes[0] = 1;
            output.Advance(size);
            if (value.HasValue) item.Write(output, value.Value);
        }

        T? Read(ref SequenceReader<byte> input)
        {
            if (triState)
            {
                if (!input.TryPeek(out byte marker)) throw Wire.DataLoss("Truncated nullable Boolean.");
                if (marker != byte.MaxValue) return item.Read(ref input);
                input.Advance(1);
                return null;
            }
            var present = Wire.ReadPresence(ref input);
            var zeros = prefix - 1 + (present ? 0 : absent);
            for (var i = 0; i < zeros; i++)
                if (!input.TryRead(out var padding) || padding != 0)
                    throw Wire.DataLoss("Truncated or nonzero nullable padding.");
            return present ? item.Read(ref input) : null;
        }
    }
}
