namespace SharpLink.Generator;

public partial class RpcGenerator
{
    // Only borrow a span across cached values. An uncached property can run arbitrary
    // user code, including a reentrant write that invalidates the current lease.
    private static bool TryAppendCachedFixedRun(
        StringBuilder sb,
        DtoCodecAnalysisModel model,
        ref int memberIndex,
        string writer,
        string cachedPrefix)
    {
        var end = memberIndex;
        var size = 0;
        while (end < model.Members.Length)
        {
            var member = model.Members[end];
            if (member.Kind != GeneratedMemberKind.Fixed || GetSemanticFixedMethod(member.TypeName) is not null)
                break;

            var keySize = GetFieldKeySize(member.FieldId, GetFixedWireTypeValue(member.FixedSize));
            size = checked(size + keySize + member.FixedSize);
            end++;
        }
        if (end - memberIndex < 2)
            return false;

        // Keep the scalar path for segmented writers and mismatched runtime layouts
        // (e.g. a different referenced enum width). Never advance over unwritten bytes.
        sb.Append($"        if ({writer} is IRpcByteBufferWriter");
        for (var index = memberIndex; index < end; index++)
        {
            var member = model.Members[index];
            sb.Append($" && global::System.Runtime.CompilerServices.Unsafe.SizeOf<{member.TypeName}>() == {member.FixedSize}");
        }
        sb.AppendLine(")");
        sb.AppendLine("        {");
        sb.AppendLine($"            var __fields = {writer}.GetSpan({size}).Slice(0, {size});");
        var offset = 0;
        for (var index = memberIndex; index < end; index++)
        {
            var member = model.Members[index];
            var key = (member.FieldId << 3) | (uint)GetFixedWireTypeValue(member.FixedSize);
            do
            {
                var current = (key & 0x7F) | (key >= 0x80 ? 0x80U : 0U);
                sb.AppendLine($"            __fields[{offset++}] = 0x{current:X2};");
                key >>= 7;
            } while (key != 0);

            // Write individual native scalars like WriteUnmanaged, never a padded tuple.
            if (IsBooleanType(member.TypeName))
                sb.AppendLine($"            __fields[{offset}] = {cachedPrefix}{index} ? (byte)1 : (byte)0;");
            else
                sb.AppendLine($"            global::System.Runtime.InteropServices.MemoryMarshal.Write(__fields.Slice({offset}, {member.FixedSize}), in {cachedPrefix}{index});");
            offset += member.FixedSize;
        }
        sb.AppendLine($"            {writer}.Advance({size});");
        sb.AppendLine("        }");
        sb.AppendLine("        else");
        sb.AppendLine("        {");
        for (var index = memberIndex; index < end; index++)
        {
            var member = model.Members[index];
            sb.AppendLine($"            RpcGeneratedCodecWire.WriteFieldKey({writer}, {member.FieldId}U, {GetWireType(member.FixedSize)});");
            sb.AppendLine(GetFixedWriteExpression(member.TypeName, cachedPrefix + index.ToString(InvariantCulture), 12, writer));
        }
        sb.AppendLine("        }");

        memberIndex = end - 1;
        return true;
    }
}
