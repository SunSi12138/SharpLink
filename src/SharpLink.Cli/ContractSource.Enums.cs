using SharpLink.Schema;
using K = SharpLink.Schema.SchemaTypeKind;

namespace SharpLink.Cli;

internal sealed partial class ContractSource
{
    // The schema indexes a type separately for native and SharpPack fields. Both
    // must describe exactly the same enum before they may share one C# declaration.
    private readonly Dictionary<string, (int Index, string Declaration, SchemaEnumMember[] Members)> _enumDeclarations =
        new(StringComparer.Ordinal);

    private SchemaEnumMember[] EnumMembers(int index, string typeName)
    {
        var declarations = schema.Enums ?? [];
        for (var i = 0; i < declarations.Count; i++)
        {
            if (declarations[i].TypeIndex != index) continue;
            var members = declarations[i].Members;
            // Diagnose the original slot before sorting for the canonical declaration.
            for (var j = 0; j < members.Count; j++)
            {
                var path = $"enums[{i}].members[{j}].name";
                var name = Identifier(members[j].Name, path: path);
                Require(name != "value__" && name != typeName, "Invalid C# enum member.", path);
            }
            return members.OrderBy(static value => value.Name, StringComparer.Ordinal).ToArray();
        }
        throw new InvalidDataException("The schema omits the original enum declaration.");
    }

    private Payload Enumeration(int index, SchemaTypeDescriptor type)
    {
        if (!_enumDeclarations.ContainsKey(type.Name))
            Register(type.Name);
        var underlying = Resolve(type.ElementTypeIndex);
        var width = schema.Types[type.ElementTypeIndex].Kind switch
        {
            K.Int8 or K.UInt8 => "1",
            K.Int16 or K.UInt16 => "2",
            K.Int32 or K.UInt32 => "4",
            K.Int64 or K.UInt64 => "8",
            _ => throw new InvalidDataException("Expected an integral enum backing type.")
        };
        var source = "global::" + type.Name;
        var parts = new List<string> { "enum-declaration/v1", source, underlying.Source };
        var members = EnumMembers(index, type.Name[(type.Name.LastIndexOf('.') + 1)..]);
        foreach (var member in members)
            parts.Add(member.Name + "=" + member.Value);
        var declaration = string.Join("|", parts);
        if (!_enumDeclarations.TryAdd(type.Name, (index, declaration, members)))
            Require(_enumDeclarations[type.Name].Declaration == declaration, "Incompatible declarations for a shared enum.");
        return new Payload(source, type.Name, Hash(["codec/v1", "enum", underlying.Codec, declaration]),
            Inline: true, Fixed: $"fixed/v1:{width}:{declaration}");
    }

    private void WriteEnumeration(SchemaTypeDescriptor type)
    {
        Line();
        var dot = type.Name.LastIndexOf('.');
        var indent = BeginNamespace(dot < 0 ? "" : type.Name[..dot]);
        Line($"{indent}public enum {type.Name[(dot + 1)..]} : {Resolve(type.ElementTypeIndex).Source}");
        Line(indent + "{");
        // Validation has already checked the signedness, range and canonical decimal spelling.
        foreach (var member in _enumDeclarations[type.Name].Members)
            Line($"{indent}    {member.Name} = {member.Value},");
        Line(indent + "}");
        EndNamespace(indent);
    }
}
