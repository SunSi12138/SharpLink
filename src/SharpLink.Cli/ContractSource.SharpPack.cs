using SharpLink.Schema;
using K = SharpLink.Schema.SchemaTypeKind;

namespace SharpLink.Cli;

internal sealed partial class ContractSource
{
    // Only reproduce the official, sequential class sidecar. An opaque SharpPackable
    // formatter or different member order will not reproduce the advertised signature.
    private const string SharpPackIdentity = "3fd7540d55dfa977bb67b4932c1a5249";
    private readonly Dictionary<int, PackedType> _packed = [];

    private sealed record PackedType(string Source, string Clr, bool Reference, bool NullableValue = false)
    {
        public string Display(bool nullable)
        {
            Require(Reference || NullableValue == nullable, "Invalid SharpPack field nullability.");
            return Reference && nullable ? Source + "?" : Source;
        }
    }

    private Payload Sidecar(int index, SchemaTypeDescriptor type)
    {
        Register(type.Name);
        var dot = type.Name.LastIndexOf('.');
        var target = Hash(["adapter-target/v2", "named", schema.AssemblyName,
            dot < 0 ? "<global namespace>" : type.Name[..dot], type.Name[(dot + 1)..], "0"]);
        var seen = new HashSet<int>();
        Visit(index);
        var parts = new List<string> { "sharppack-sidecar-wire/v1" };
        foreach (var node in seen.Select(i => schema.Types[i]).Where(t => t.Kind == K.Struct)
                     .OrderBy(t => t.Name, StringComparer.Ordinal))
        {
            parts.Add("global::" + node.Name);
            parts.Add("ref");
            parts.Add(node.Fields!.Count.ToString(Invariant));
            foreach (var field in node.Fields)
            {
                parts.Add(field.Slot.ToString(Invariant));
                parts.Add(field.Name);
                parts.Add(Packed(field.TypeIndex).Clr);
            }
        }
        var closed = Hash(["adapter-target/sharppack-sidecar/v1", target, Hash(parts)]);
        var codec = Hash(["codec/v1", "adapter-closed/v2", SharpPackIdentity, closed]);
        return new Payload("global::" + type.Name, type.Name, codec, Reference: true);

        void Visit(int current)
        {
            if (!seen.Add(current)) return;
            var t = schema.Types[current];
            if (t.ElementTypeIndex >= 0) Visit(t.ElementTypeIndex);
            if (t.Fields is not null)
                foreach (var field in t.Fields)
                    Visit(field.TypeIndex);
        }
    }

    private PackedType Packed(int index)
    {
        if (_packed.TryGetValue(index, out var existing)) return existing;
        var type = schema.Types[index];
        PackedType result;
        switch (type.Kind)
        {
            case K.String:
                result = new("string", "string", true);
                break;
            case K.Nullable:
                var scalar = Packed(type.ElementTypeIndex);
                Require(!scalar.Reference && !scalar.NullableValue, "Expected a fixed SharpPack scalar.");
                result = new(scalar.Source + "?", scalar.Clr + "?", false, true);
                break;
            case K.Map:
                const string map = "global::System.Collections.Generic.Dictionary";
                var key = Packed(type.KeyTypeIndex);
                var value = Packed(type.ElementTypeIndex);
                Require(key.Source == "string", "Expected a SharpPack string key.");
                result = new($"{map}<string, {value.Display(type.ElementNullable)}>", $"{map}<string, {value.Clr}>", true);
                break;
            case K.Array:
                // The SDK always describes SharpPack byte sequences as Bytes, including List<byte>.
                Require(schema.Types[type.ElementTypeIndex].Kind != K.UInt8,
                    "A SharpPack byte sequence requires the Bytes layout.", $"types[{index}].kind");
                var item = Packed(type.ElementTypeIndex);
                var name = item.Display(type.ElementNullable);
                const string list = "global::System.Collections.Generic.List";
                result = type.Name.EndsWith("[]", StringComparison.Ordinal)
                    ? new(name + "[]", item.Clr + "[]", true)
                    : new($"{list}<{name}>", $"{list}<{item.Clr}>", true);
                break;
            case K.GeneratedArray or K.GeneratedMap or K.GeneratedNullable or K.BuiltInNullable or
                K.GeneratedStruct or K.GeneratedClass or K.GeneratedString or K.Timestamp or K.Uuid:
                throw new InvalidDataException("Unsupported SharpPack member codec.");
            default:
                var member = Resolve(index);
                result = new(member.Source, member.Source, member.Reference);
                break;
        }
        Require(result.Source.Replace("global::", "", StringComparison.Ordinal) == type.Name,
            "Declared SharpPack field name is inconsistent with its wire layout.");
        _packed.Add(index, result);
        return result;
    }

    private void WriteSidecar(int index, SchemaTypeDescriptor type)
    {
        Line();
        var dot = type.Name.LastIndexOf('.');
        var indent = BeginNamespace(dot < 0 ? "" : type.Name[..dot]);
        var name = type.Name[(dot + 1)..];
        Line(indent + "[global::SharpLink.Sdk.RpcCodecAdapter(typeof(global::SharpLink.Serializer.SharpPack.SharpPackRpcCodecAdapter))]");
        Line($"{indent}public sealed class {name}");
        Line(indent + "{");
        var names = MemberNames(index, type, name);
        foreach (var field in type.Fields!)
        {
            var member = Packed(field.TypeIndex);
            var suffix = MemberSuffix(names, field.Name, member.Reference && !field.IsNullable);
            Line($"{indent}    public {member.Display(field.IsNullable)} {field.Name}{suffix}");
        }
        Line(indent + "}");
        EndNamespace(indent);
    }
}
