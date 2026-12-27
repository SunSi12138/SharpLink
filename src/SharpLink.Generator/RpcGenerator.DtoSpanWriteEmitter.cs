namespace SharpLink.Generator;

public partial class RpcGenerator
{
    // All getters and size checks have completed before the lease. No nested
    // codec, property getter or second writer call can invalidate this span.
    private static void AppendDtoSpanWrite(StringBuilder sb, DtoCodecAnalysisModel model)
    {
        sb.AppendLine("            var __payload = __rpcWriter.GetSpan(checked(__encodedSize + 4));");
        var indent = "            ";
        var hasScalar = false;
        foreach (var member in model.Members)
        {
            if (member.Kind == GeneratedMemberKind.String)
                continue;
            sb.Append(hasScalar ? " || " : "            if (");
            sb.Append($"global::System.Runtime.CompilerServices.Unsafe.SizeOf<{member.FixedTypeName}>() != {member.FixedSize}");
            hasScalar = true;
        }
        if (hasScalar)
        {
            // A referenced enum could change width after code generation. Release
            // the reservation and let the existing scalar path handle that layout.
            sb.AppendLine(")");
            sb.AppendLine("                __rpcWriter.Advance(0);");
            sb.AppendLine("            else");
            sb.AppendLine("            {");
            indent += "    ";
        }

        sb.AppendLine($"{indent}var __offset = 0;");
        if (model.IsReferenceType)
            sb.AppendLine($"{indent}__payload[__offset++] = 1;");
        for (var index = 0; index < model.Members.Length; index++)
        {
            var member = model.Members[index];
            var nullKey = member.FieldId << 3;
            if (member.Kind == GeneratedMemberKind.Fixed)
            {
                AppendSpanScalarWrite(sb, member, $"__fixed_{index}", indent);
                continue;
            }

            var isString = member.Kind == GeneratedMemberKind.String;
            var missing = isString ? $"__string_{index} is null" : $"!__nullable_{index}.HasValue";
            sb.AppendLine($"{indent}if ({missing})");
            sb.AppendLine($"{indent}    __payload[__offset++] = 0x{nullKey:X2};");
            sb.AppendLine($"{indent}else");
            sb.AppendLine($"{indent}{{");
            if (isString)
            {
                sb.AppendLine($"{indent}    __payload[__offset++] = 0x{nullKey + 6:X2};");
                sb.AppendLine($"{indent}    global::System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(__payload.Slice(__offset), __stringByteCount_{index});");
                sb.AppendLine($"{indent}    __offset += sizeof(int);");
                sb.AppendLine($"{indent}    global::System.MemoryExtensions.AsSpan(__string_{index}).CopyTo(global::System.Runtime.InteropServices.MemoryMarshal.Cast<byte, char>(__payload.Slice(__offset, __stringByteCount_{index})));");
                sb.AppendLine($"{indent}    __offset += __stringByteCount_{index};");
            }
            else
            {
                sb.AppendLine($"{indent}    var __scalar = __nullable_{index}.GetValueOrDefault();");
                AppendSpanScalarWrite(sb, member, "__scalar", indent + "    ");
            }
            sb.AppendLine($"{indent}}}");
        }
        sb.AppendLine($"{indent}__payload[__offset++] = 0;");
        sb.AppendLine($"{indent}__rpcWriter.Advance(__offset);");
        sb.AppendLine($"{indent}return;");
        if (hasScalar)
            sb.AppendLine("            }");
    }

    private static void AppendSpanScalarWrite(
        StringBuilder sb, DtoMemberAnalysisModel member, string value, string indent)
    {
        var key = (member.FieldId << 3) | (uint)GetFixedWireTypeValue(member.FixedSize);
        sb.AppendLine($"{indent}__payload[__offset++] = 0x{key:X2};");
        if (IsBooleanType(member.FixedTypeName!))
        {
            sb.AppendLine($"{indent}__payload[__offset++] = {value} ? (byte)1 : (byte)0;");
        }
        else
        {
            sb.AppendLine($"{indent}global::System.Runtime.InteropServices.MemoryMarshal.Write(__payload.Slice(__offset, {member.FixedSize}), in {value});");
            sb.AppendLine($"{indent}__offset += {member.FixedSize};");
        }
    }
}
