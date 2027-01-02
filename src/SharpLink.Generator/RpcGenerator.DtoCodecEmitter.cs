namespace SharpLink.Generator;

public partial class RpcGenerator
{
    private static void AppendDtoCodec(
        StringBuilder sb,
        DtoCodecAnalysisModel model,
        IReadOnlyDictionary<string, string> concreteCodecTypes,
        bool directReadItem)
    {
        var complexMembers = model.Members
            .Where(static member => member.Kind == GeneratedMemberKind.Complex)
            .ToArray();
        // Direct DTO member calls do not infer a response type. An outer nullable
        // annotation alone can keep the concrete child codec. Sizing and snapshot
        // fields always retain the declared annotations, including the outer one.
        string BindingType(DtoMemberAnalysisModel member)
            => member.TypeName == member.CodecLookupTypeName + "?" &&
               concreteCodecTypes.ContainsKey(member.CodecLookupTypeName)
                ? member.CodecLookupTypeName
                : member.TypeName;

        var hasDirectString = model.Members.Any(static member => member.Kind == GeneratedMemberKind.String);
        var hasComplex = complexMembers.Length != 0;
        var complexIndexes = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var index = 0; index < complexMembers.Length; index++)
            complexIndexes.Add(complexMembers[index].Name, index);

        var composite = hasComplex ? $", IRpcGeneratedCompositeCodec<{model.TypeName}>" : "";
        sb.AppendLine($"internal sealed class {model.CodecName} : IRpcCodec<{model.TypeName}>, IRpcSizedCodec<{model.TypeName}>{composite}");
        sb.AppendLine("{");
        sb.AppendLine("    private readonly RpcGeneratedSnapshotPool? __snapshotPool;");
        sb.AppendLine();
        sb.AppendLine("    private __SizedSnapshot RentSnapshot()");
        sb.AppendLine("    {");
        sb.AppendLine("        if (__snapshotPool?.TryRent() is __SizedSnapshot pooled)");
        sb.AppendLine("            return pooled;");
        sb.AppendLine("        return new __SizedSnapshot();");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine("    private void ReturnSnapshot(__SizedSnapshot snapshot)");
        sb.AppendLine("    {");
        sb.AppendLine("        snapshot.Fields = default;");
        sb.AppendLine("        __snapshotPool?.Return(snapshot);");
        sb.AppendLine("    }");
        sb.AppendLine();
        for (var index = 0; index < complexMembers.Length; index++)
        {
            var member = complexMembers[index];
            sb.AppendLine(
                $"    private readonly {GetCodecStorageType(BindingType(member), member.CodecLookupTypeName, concreteCodecTypes)} __codec_{index};");
            sb.AppendLine(
                $"    private readonly IRpcSizedCodec<{member.TypeName}>? __sizedCodec_{index};");
        }
        sb.AppendLine("    private readonly bool __canExactSize;");
        sb.AppendLine();
        sb.AppendLine($"    internal {model.CodecName}(IRpcCodecProvider provider)");
        sb.AppendLine("    {");
        sb.AppendLine("        ArgumentNullException.ThrowIfNull(provider);");
        AppendBindingCache(sb, model.TypeName, model.CodecName, concreteCodecTypes);
        sb.AppendLine("        __snapshotPool = RpcGeneratedSnapshotPool.Create(provider, global::System.Runtime.CompilerServices.Unsafe.SizeOf<__SnapshotFields>());");
        for (var index = 0; index < complexMembers.Length; index++)
        {
            var member = complexMembers[index];
            sb.AppendLine(
                $"        __codec_{index} = {GetCodecResolveExpression("provider", BindingType(member), member.CodecLookupTypeName, concreteCodecTypes)};");
            sb.AppendLine(
                $"        __sizedCodec_{index} = (object)__codec_{index} as IRpcSizedCodec<{member.TypeName}>;");
        }
        sb.AppendLine("        __canExactSize = true;");
        for (var index = 0; index < complexMembers.Length; index++)
        {
            sb.AppendLine($"        if (__sizedCodec_{index} is null || !__sizedCodec_{index}.CanExactSize)");
            sb.AppendLine("            __canExactSize = false;");
        }
        sb.AppendLine("    }");
        sb.AppendLine();
        AppendCollectionBindingConstructor(sb, model.TypeName, model.CodecName, concreteCodecTypes,
            model.Members.Select((member, slot) => (member, slot))
                .Where(static item => item.member.Kind == GeneratedMemberKind.Complex)
                .Select((item, index) => new BindingChild(item.member.CodecLookupTypeName, $"__codec_{index}",
                    item.slot, BindingType(item.member), item.member.TypeName)).ToArray(), dto: true);
        sb.AppendLine("    public bool CanExactSize => __canExactSize;");
        sb.AppendLine();
        foreach (var member in model.Members.Where(static member => member.GuardNull))
        {
            var initial = member.Required ? " = SharpLinkErrorCode.InvalidArgument" : "";
            sb.AppendLine($"    private readonly SharpLinkErrorCode? __nullError_{member.FieldId}{initial};");
            sb.AppendLine($"    private {member.TypeName} __ForWrite_{member.FieldId}({member.TypeName} item)");
            sb.AppendLine("    {");
            sb.AppendLine($"        if (item is null && __nullError_{member.FieldId} is {{ }} error)");
            sb.AppendLine($"            throw new SharpLinkException(error, \"RPC member '{EscapeString(member.Name)}' cannot be null.\");");
            sb.AppendLine("        return item!;");
            sb.AppendLine("    }");
            sb.AppendLine();
        }
        AppendDtoSerializeMethod(sb, model, complexIndexes, hasDirectString, hasComplex);
        sb.AppendLine();
        AppendDtoEncodedSizeMethod(sb, model, complexIndexes);
        sb.AppendLine();
        AppendDtoDeserializeMethod(sb, model, complexIndexes);
        if (directReadItem)
            AppendDtoCollectionItemReader(sb, model);
        AppendDtoFactory(sb, model);
        sb.AppendLine("}");
        sb.AppendLine();
    }
}
