using System.Buffers;
using System.Runtime.CompilerServices;
using SharpLink.Abstractions;
using SharpLink.Abstractions.Generated;
using SharpLink.Schema;
using Wire = SharpLink.Abstractions.Generated.RpcGeneratedCodecWire;

namespace SharpLink.DynamicClient.Emit;

internal delegate T Reader<T>(ref SequenceReader<byte> input);
internal delegate ITuple RecordFactory(ReadOnlySpan<object?> fields);

// Only the channel and explicit caller-facing boundary erase T. Nested scalars and
// array elements travel between the emitted field instructions and typed delegates.
internal abstract class Codec(Type valueType) : IRpcCodec<object?>
{
    internal static readonly Codec Empty = new Codec<object?>(
        static (_, value) => { if (value is not null) throw Invalid("Expected no arguments."); },
        static (ref SequenceReader<byte> _) => null);

    // Project default(ImmutableArray<T>) as a null T[] only at the Emit boundary.
    // The channel and interceptors must still enforce the non-nullable RPC signature.
    internal sealed class ArrayResponse(Codec projection) : IRpcCodec<object?>
    {
        private static readonly object DefaultArray = new();
        internal static object? Project(object? value) => ReferenceEquals(value, DefaultArray) ? null : value;
        public object Deserialize(in ReadOnlySequence<byte> buffer) => projection.Deserialize(buffer) ?? DefaultArray;
        public void Serialize(in object? value, IBufferWriter<byte> buffer) => projection.Serialize(Project(value), buffer);
    }

    internal ArrayResponse? ImmutableResponse { get; private set; }
    internal void EnableArrayDefault() => ImmutableResponse = new(this);
    internal Type ValueType { get; } = valueType;
    internal RecordFactory? CreateRecord { get; init; }
    internal int FieldCount { get; init; }
    internal abstract object Field(SchemaFieldDescriptor field);
    internal abstract Codec Collection(WireShape shape);
    internal abstract Codec Map(Codec key, WireShape shape);
    internal bool Optional { get; init; }

    // One synchronous codec operation owns one expansion budget, including nested
    // containers and framed slices. Save/restore for re-entrant IBufferWriter callbacks.
    [ThreadStatic] private static int _remaining;
    internal readonly struct Budget : IDisposable
    {
        private readonly int _previous;
        public Budget()
        {
            _previous = _remaining;
            _remaining = Wire.MaximumCollectionItems;
        }

        public void Dispose() => _remaining = _previous;
    }

    internal static void Charge(int count)
    {
        if ((uint)count > (uint)_remaining)
            throw new SharpLinkException(SharpLinkErrorCode.ResourceExhausted, "Collection expansion budget exceeded.");
        _remaining -= count;
    }

    // The shared generated-code reader accepts padded varints for compatibility. Schema
    // clients additionally require the shortest representation, including across segments.
    internal static void RequireCanonical(uint value, long width)
    {
        if (width > 1 && value < (1u << (7 * ((int)width - 1))))
            throw Wire.DataLoss("Overlong variable-length integer.");
    }

    internal static SharpLinkException Invalid(string message) => new(SharpLinkErrorCode.InvalidArgument, message);
    public abstract void Serialize(in object? value, IBufferWriter<byte> buffer);
    public abstract object? Deserialize(in ReadOnlySequence<byte> buffer);
}

internal sealed partial class Codec<T>(Action<IBufferWriter<byte>, T> write, Reader<T> read,
    RpcGeneratedWireType wire = RpcGeneratedWireType.LengthDelimited) : Codec(typeof(T))
{
    internal Action<IBufferWriter<byte>, T> Write { get; } = write;
    internal Reader<T> Read { get; } = read;
    internal RpcGeneratedWireType WireType { get; } = wire;

    internal Codec<T>? InlinePayload { get; init; }
    private static readonly Type BoxedType = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);

    public override void Serialize(in object? value, IBufferWriter<byte> buffer)
    {
        using var budget = new Budget();
        Write(buffer, Cast(value, true));
    }

    public override object? Deserialize(in ReadOnlySequence<byte> buffer)
    {
        using var budget = new Budget();
        var reader = new SequenceReader<byte>(buffer);
        var result = Read(ref reader);
        Wire.EnsureFullyConsumed(reader);
        return result;
    }

    internal static T Cast(object? value, bool nullable)
    {
        if (value is T result && value.GetType() == BoxedType) return result;
        if (nullable && value is null && default(T) is null) return default!;
        throw Invalid("Value has the wrong CLR type or nullability for this schema slot.");
    }

    internal override object Field(SchemaFieldDescriptor field) => new Edge<T>(this, field);

    internal override Codec Collection(WireShape shape)
    {
        var framed = shape.FramesItems;
        var nullable = shape.Descriptor.ElementNullable;
        var element = new Edge<T>(this, new(0, "", 0, IsNullable: nullable, IsLengthDelimited: framed));
        return new Codec<T[]?>(WriteArray, ReadArray);

        void WriteArray(IBufferWriter<byte> output, T[]? values)
        {
            Charge(values?.Length ?? 0);
            if (framed) Wire.WriteCollectionCount(output, values?.Length ?? 0, values is null);
            else Wire.WriteUnmanaged(output, values?.Length ?? -1);
            if (values is not null)
                foreach (var value in values) element.Write(output, value);
        }

        T[]? ReadArray(ref SequenceReader<byte> input)
        {
            var start = input.Consumed;
            int count = framed ? Wire.ReadCollectionCount(ref input) : Wire.ReadUnmanaged<int>(ref input);
            if (framed) RequireCanonical((uint)(count + 1), input.Consumed - start);
            if (count == -1) return null;
            if ((uint)count > Wire.MaximumCollectionItems || count > input.Remaining / shape.MinimumItemBytes)
                throw Wire.DataLoss("Invalid array element count.");
            Charge(count);
            var values = new T[count];
            for (var i = 0; i < values.Length; i++) values[i] = element.Read(ref input);
            return values;
        }
    }
}

// Nullability, framing and tags belong to a reference to a node, not to the node itself.
internal sealed class Edge<T>(Codec<T> codec, SchemaFieldDescriptor field)
{
    // Inline tagged nullable scalars carry presence in the field key.
    private readonly Codec<T> _payload = field.FieldId != 0 && !field.IsLengthDelimited
        ? codec.InlinePayload ?? codec : codec;
    private readonly RpcGeneratedWireType _wire = field.IsLengthDelimited
        ? RpcGeneratedWireType.LengthDelimited : codec.WireType;

    private readonly bool _allowsNullProjection = field.IsNullable || codec.Optional || codec.ImmutableResponse is not null;

    public T Extract(ReadOnlySpan<object?> fields) => Codec<T>.Cast(fields[field.Slot], _allowsNullProjection);

    public void Write(IBufferWriter<byte> output, T value)
    {
        if (value is null && !_allowsNullProjection) throw Codec.Invalid("Unexpected null field.");
        if (field.FieldId != 0)
        {
            var nullKey = value is null && !field.IsLengthDelimited;
            Wire.WriteFieldKey(output, field.FieldId, nullKey ? RpcGeneratedWireType.Null : _wire);
            if (nullKey) return;
        }
        if (!field.IsLengthDelimited) _payload.Write(output, value);
        else if (output is IRpcByteBufferWriter packet)
        {
            var token = Wire.BeginLength(packet);
            codec.Write(output, value);
            Wire.EndLength(packet, token);
        }
        else
        {
            var buffer = new ArrayBufferWriter<byte>();
            codec.Write(buffer, value);
            Wire.WriteUnmanaged(output, buffer.WrittenCount);
            output.Write(buffer.WrittenSpan);
        }
    }

    public T Read(ref SequenceReader<byte> input)
    {
        if (field.FieldId != 0)
        {
            var start = input.Consumed;
            if (!Wire.TryReadField(ref input, out var id, out var wire) || id != field.FieldId)
                throw Wire.DataLoss("Unexpected tagged field ID or order.");
            Codec.RequireCanonical((id << 3) | (byte)wire, input.Consumed - start);
            if (wire == RpcGeneratedWireType.Null && !field.IsLengthDelimited && _allowsNullProjection && default(T) is null)
                return default!;
            Wire.EnsureWireType(wire, _wire);
        }
        T value;
        if (field.IsLengthDelimited)
        {
            var nested = new SequenceReader<byte>(Wire.ReadLengthDelimited(ref input));
            value = codec.Read(ref nested);
            Wire.EnsureFullyConsumed(nested);
        }
        else value = _payload.Read(ref input);
        // Inline tagged fields encode null only in the key, never in a second payload marker.
        if (value is null && (!_allowsNullProjection || field.FieldId != 0 && !field.IsLengthDelimited))
            throw Wire.DataLoss("Unexpected null field.");
        return value;
    }
}
