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
        foreach (var member in model.Members)
        {
            var nullKey = member.FieldId << 3;
            var target = $"local_{member.Identifier}";
            if (member.Kind == GeneratedMemberKind.Fixed)
            {
                AppendSpanScalarRead(sb, member.TypeName, target, nullKey, member.FixedSize, "            ");
            }
            else
            {
                sb.AppendLine($"            if (!__fields.IsEmpty && __fields[0] == 0x{nullKey:X2})");
                sb.AppendLine("            {");
                sb.AppendLine("                __fields = __fields.Slice(1);");
                sb.AppendLine("            }");
                sb.AppendLine("            else");
                sb.AppendLine("            {");
                if (member.Kind == GeneratedMemberKind.String)
                {
                    sb.AppendLine($"                if (__fields.Length < 5 || __fields[0] != 0x{nullKey + 6:X2})");
                    sb.AppendLine("                    break;");
                    sb.AppendLine("                var __length = global::System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(__fields.Slice(1));");
                    sb.AppendLine("                if (__length < 0 || (__length & 1) != 0 || __length > RpcGeneratedCodecWire.MaximumStringPayloadBytes || __length > __fields.Length - 5)");
                    sb.AppendLine("                    break;");
                    sb.AppendLine($"                {target} = new string(global::System.Runtime.InteropServices.MemoryMarshal.Cast<byte, char>(__fields.Slice(5, __length)));");
                    sb.AppendLine("                __fields = __fields.Slice(5 + __length);");
                }
                else
                {
                    AppendSpanScalarRead(sb, member.FixedTypeName!, target, nullKey, member.FixedSize, "                ");
                }
                sb.AppendLine("            }");
            }
            if (member.Required)
                sb.AppendLine($"            seen_{member.Identifier} = true;");
        }
        sb.AppendLine("        } while (false);");
        sb.AppendLine("        reader.Advance(reader.UnreadSpan.Length - __fields.Length);");
    }

    private static void AppendSpanScalarRead(
        StringBuilder sb, string type, string target, uint nullKey, int size, string indent)
    {
        var key = nullKey | (uint)GetFixedWireTypeValue(size);
        var isBoolean = IsBooleanType(type);
        var validation = isBoolean ? " || __fields[1] > 1" : string.Empty;
        sb.AppendLine($"{indent}if (__fields.Length < {1 + size} || __fields[0] != 0x{key:X2}{validation} || global::System.Runtime.CompilerServices.Unsafe.SizeOf<{type}>() != {size})");
        sb.AppendLine($"{indent}    break;");
        if (isBoolean)
            sb.AppendLine($"{indent}{target} = __fields[1] == 1;");
        else
            sb.AppendLine($"{indent}{target} = global::System.Runtime.InteropServices.MemoryMarshal.Read<{type}>(__fields.Slice(1, {size}));");
        sb.AppendLine($"{indent}__fields = __fields.Slice({size + 1});");
    }
}
