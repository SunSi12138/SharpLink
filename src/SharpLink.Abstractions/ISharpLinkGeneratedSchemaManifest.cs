namespace SharpLink.Abstractions.Generated;

/// <summary>Optional static schema data on a source-generated assembly manifest.</summary>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public interface ISharpLinkGeneratedSchemaManifest : ISharpLinkGeneratedAssemblyManifest
{
    /// <summary>Returns the UTF-8 schema for the exact contract type or an empty span.</summary>
    ReadOnlySpan<byte> GetSchema(Type contractType);
}
