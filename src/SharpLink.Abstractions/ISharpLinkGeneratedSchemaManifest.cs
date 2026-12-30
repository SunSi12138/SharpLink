namespace SharpLink.Abstractions.Generated;

/// <summary>Optional static schema data on a source-generated assembly manifest.</summary>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public interface ISharpLinkGeneratedSchemaManifest : ISharpLinkGeneratedAssemblyManifest
{
    /// <summary>Returns the enriched schema when available. Earlier manifests retain the original representation.</summary>
    ReadOnlySpan<byte> GetSchemaWithEnumMembers(Type contractType) => GetSchema(contractType);

    /// <summary>Returns the UTF-8 schema for the exact contract type or an empty span.</summary>
    ReadOnlySpan<byte> GetSchema(Type contractType);

    /// <summary>True only for contracts proven portable by the generator. Earlier generators supply no proof.</summary>
    bool IsPortableContract(Type contractType) => false;
}
