namespace SharpLink.Generator;

internal sealed record DtoCodecAnalysisResult(
    EquatableArray<DtoCodecAnalysisModel> Codecs,
    EquatableArray<DtoCodecAnalysisModel> ContractCodecs);

internal sealed record DtoCodecAnalysisModel(
    string TypeName,
    string CodecName,
    bool IsReferenceType,
    ulong CodecHashHigh,
    ulong CodecHashLow,
    EquatableArray<DtoMemberAnalysisModel> Members,
    EquatableArray<string> ConstructorMembers);

internal sealed record DtoMemberAnalysisModel(
    string Name,
    string Identifier,
    string TypeName,
    string CodecLookupTypeName,
    uint FieldId,
    GeneratedMemberKind Kind,
    string? FixedTypeName,
    int FixedSize,
    bool Required,
    bool GuardNull,
    bool InitializerBound);

public partial class RpcGenerator
{
    internal static DtoCodecAnalysisResult CreateDtoCodecAnalysisResult(
        ImmutableArray<GeneratedCodecModel> codecs,
        ImmutableArray<GeneratedCodecModel> contractCodecs)
        => new(
            CreateDtoCodecAnalysisModels(codecs),
            CreateDtoCodecAnalysisModels(contractCodecs));

    private static ImmutableArray<DtoCodecAnalysisModel> CreateDtoCodecAnalysisModels(
        ImmutableArray<GeneratedCodecModel> codecs)
        => codecs
            .Where(static codec => codec.Kind == GeneratedCodecKind.Dto)
            .Select(codec => new DtoCodecAnalysisModel(
                codec.TypeName,
                codec.CodecName,
                codec.IsReferenceType,
                codec.CodecHashHigh,
                codec.CodecHashLow,
                codec.Members.Select(member => new DtoMemberAnalysisModel(
                    member.Name,
                    member.Identifier,
                    member.DisplayTypeName,
                    member.TypeName,
                    member.FieldId,
                    member.Kind,
                    member.FixedTypeName,
                    member.FixedSize,
                    member.Required,
                    member.Required ? member.NonNullableReference :
                        codec.CollectionBindings.Any(use => use.NonNullFields.Contains(member.FieldId)),
                    member.InitializerBound)).ToImmutableArray(),
                codec.ConstructorMembers))
            .ToImmutableArray();
}
