using SharpLink.Abstractions;
using K = SharpLink.Abstractions.SchemaTypeKind;

namespace SharpLink;

// The 4.0 schema keeps immutable arrays in the existing array and byte layouts.
// Match only the generator's complete declaration. A wrapper such as
// ImmutableArray<int>[] is an ordinary array and cannot use the inner marker.
internal static class ImmutableArraySchema
{
    private const string Prefix = "System.Collections.Immutable.ImmutableArray<";

    internal static bool Matches(IReadOnlyList<SchemaTypeDescriptor> types, SchemaTypeDescriptor type)
    {
        if (type.Kind == K.Bytes)
            return type.Name == Prefix + "byte>";
        if (type.Kind is not (K.Array or K.GeneratedArray) || (uint)type.ElementTypeIndex >= (uint)types.Count ||
            !type.Name.StartsWith(Prefix, StringComparison.Ordinal) || type.Name[^1] != '>' ||
            type.Name.Length <= Prefix.Length + 1)
            return false;

        var argument = type.Name.AsSpan(Prefix.Length, type.Name.Length - Prefix.Length - 1);
        var element = types[type.ElementTypeIndex].Name.AsSpan();
        return argument.SequenceEqual(element) ||
            type.ElementNullable && argument[^1] == '?' && argument[..^1].SequenceEqual(element);
    }
}
