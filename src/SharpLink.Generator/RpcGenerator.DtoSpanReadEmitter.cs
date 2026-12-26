namespace SharpLink.Generator;

public partial class RpcGenerator
{
    // One-byte keys bound both the amount of generated code and the number of
    // comparisons. Semantic scalars must always use their validating wire helpers.
    private static bool CanUseDirectDtoSpan(DtoCodecAnalysisModel model)
    {
        if (model.Members.Length < 2)
            return false;
        foreach (var member in model.Members)
        {
            if (member.FieldId >= 16 || member.Kind == GeneratedMemberKind.Complex)
                return false;
            if (member.Kind != GeneratedMemberKind.String &&
                GetSemanticFixedMethod(member.FixedTypeName ?? member.TypeName) is not null)
                return false;
        }
        return true;
    }

    private static void AppendDtoSpanRead(StringBuilder sb, DtoCodecAnalysisModel model)
    {
        // Commit only complete fields, in wire order. At any mismatch the ordinary
        // tagged decoder resumes at that field's key, without re-creating strings
        // or losing required-member state. It also checks the terminator and tail.
        sb.AppendLine("        var __fields = reader.UnreadSpan;");
        sb.AppendLine("        do");
        sb.AppendLine("        {");
        AppendOrderedDtoFields(sb, model, collectionItem: false);
        sb.AppendLine("        } while (false);");
        sb.AppendLine("        reader.Advance(reader.UnreadSpan.Length - __fields.Length);");
    }

    private static void AppendDtoCollectionItemReader(StringBuilder sb, DtoCodecAnalysisModel model)
    {
        var itemType = model.IsReferenceType ? model.TypeName + "?" : model.TypeName;
        sb.AppendLine();
        sb.AppendLine($"    internal bool TryDeserializeOrdered(global::System.ReadOnlySpan<byte> __fields, out {itemType} item)");
        sb.AppendLine("    {");
        sb.AppendLine("        item = default;");
        if (model.IsReferenceType)
        {
            sb.AppendLine("        if (__fields.Length == 1 && __fields[0] == 0)");
            sb.AppendLine("            return true;");
            sb.AppendLine("        if (__fields.IsEmpty || __fields[0] != 1)");
            sb.AppendLine("            return false;");
            sb.AppendLine("        __fields = __fields.Slice(1);");
        }
        foreach (var member in model.Members)
        {
            if (member.Kind == GeneratedMemberKind.String)
                sb.AppendLine($"        global::System.ReadOnlySpan<byte> __text_{member.Identifier} = default;");
            else
                sb.AppendLine($"        {member.TypeName} local_{member.Identifier} = default;");
        }
        AppendOrderedDtoFields(sb, model, collectionItem: true);
        sb.AppendLine("        if (__fields.Length != 1 || __fields[0] != 0)");
        sb.AppendLine("            return false;");

        // A failed probe restarts at the frame prefix. Defer allocations and user
        // code until every field and the exact terminator have been verified.
        foreach (var member in model.Members.Where(static member => member.Kind == GeneratedMemberKind.String))
        {
            var bytes = $"__text_{member.Identifier}";
            sb.AppendLine($"        {member.TypeName} local_{member.Identifier} = {bytes}.IsEmpty ? null! : new string(global::System.Runtime.InteropServices.MemoryMarshal.Cast<byte, char>({bytes}.Slice(sizeof(int))));");
        }
        AppendDtoConstruction(sb, model, "item =");
        sb.AppendLine("        return true;");
        sb.AppendLine("    }");
    }

    private static void AppendOrderedDtoFields(StringBuilder sb, DtoCodecAnalysisModel model, bool collectionItem)
    {
        var indent = collectionItem ? "        " : "            ";
        var mismatch = collectionItem ? "return false;" : "break;";
        foreach (var member in model.Members)
        {
            var nullKey = member.FieldId << 3;
            var target = $"local_{member.Identifier}";
            if (member.Kind == GeneratedMemberKind.Fixed)
            {
                AppendSpanScalarRead(sb, member.TypeName, target, nullKey, member.FixedSize, indent, mismatch);
            }
            else
            {
                sb.AppendLine($"{indent}if (!__fields.IsEmpty && __fields[0] == 0x{nullKey:X2})");
                sb.AppendLine($"{indent}{{");
                if (collectionItem && member.Required && member.NonNullableReference)
                    sb.AppendLine($"{indent}    return false;");
                else
                    sb.AppendLine($"{indent}    __fields = __fields.Slice(1);");
                sb.AppendLine($"{indent}}}");
                sb.AppendLine($"{indent}else");
                sb.AppendLine($"{indent}{{");
                if (member.Kind == GeneratedMemberKind.String)
                {
                    sb.AppendLine($"{indent}    if (__fields.Length < 5 || __fields[0] != 0x{nullKey + 6:X2})");
                    sb.AppendLine($"{indent}        {mismatch}");
                    sb.AppendLine($"{indent}    var __length = global::System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(__fields.Slice(1));");
                    sb.AppendLine($"{indent}    if (__length < 0 || (__length & 1) != 0 || __length > RpcGeneratedCodecWire.MaximumStringPayloadBytes || __length > __fields.Length - 5)");
                    sb.AppendLine($"{indent}        {mismatch}");
                    // Keep the length prefix so an empty string differs from a null field.
                    if (collectionItem)
                        sb.AppendLine($"{indent}    __text_{member.Identifier} = __fields.Slice(1, sizeof(int) + __length);");
                    else
                        sb.AppendLine($"{indent}    {target} = new string(global::System.Runtime.InteropServices.MemoryMarshal.Cast<byte, char>(__fields.Slice(5, __length)));");
                    sb.AppendLine($"{indent}    __fields = __fields.Slice(5 + __length);");
                }
                else
                {
                    AppendSpanScalarRead(sb, member.FixedTypeName!, target, nullKey, member.FixedSize, indent + "    ", mismatch);
                }
                sb.AppendLine($"{indent}}}");
            }
            if (member.Required && !collectionItem)
                sb.AppendLine($"            seen_{member.Identifier} = true;");
        }
    }

    private static void AppendSpanScalarRead(
        StringBuilder sb, string type, string target, uint nullKey, int size, string indent, string mismatch)
    {
        var key = nullKey | (uint)GetFixedWireTypeValue(size);
        var isBoolean = IsBooleanType(type);
        var validation = isBoolean ? " || __fields[1] > 1" : string.Empty;
        sb.AppendLine($"{indent}if (__fields.Length < {1 + size} || __fields[0] != 0x{key:X2}{validation} || global::System.Runtime.CompilerServices.Unsafe.SizeOf<{type}>() != {size})");
        sb.AppendLine($"{indent}    {mismatch}");
        if (isBoolean)
            sb.AppendLine($"{indent}{target} = __fields[1] == 1;");
        else
            sb.AppendLine($"{indent}{target} = global::System.Runtime.InteropServices.MemoryMarshal.Read<{type}>(__fields.Slice(1, {size}));");
        sb.AppendLine($"{indent}__fields = __fields.Slice({size + 1});");
    }
}
