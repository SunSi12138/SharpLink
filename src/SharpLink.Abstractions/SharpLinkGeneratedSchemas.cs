namespace SharpLink.Abstractions;

/// <summary>Looks up local, opt-in schema data without enabling remote introspection.</summary>
public static class SharpLinkGeneratedSchemas
{
    /// <summary>Returns the registered contract's UTF-8 schema, or an empty span if unavailable.</summary>
    public static ReadOnlySpan<byte> Get<TContract>() => Get(typeof(TContract));

    /// <summary>Returns the registered contract's UTF-8 schema, or an empty span if unavailable.</summary>
    /// <remarks>
    /// Lookup uses type identity, so assemblies loaded into different contexts may publish different
    /// schemas for the same logical contract. No process-wide cache retains the contract or its assembly.
    /// </remarks>
    public static ReadOnlySpan<byte> Get(Type contractType)
    {
        ArgumentNullException.ThrowIfNull(contractType);
        foreach (var manifest in SharpLinkGeneratedAssemblyCatalog.CreateSnapshot())
        {
            if (manifest is ISharpLinkGeneratedSchemaManifest schemas && manifest.OwnerAssembly == contractType.Assembly)
                return schemas.GetSchemaWithEnumMembers(contractType);
        }

        return default;
    }
}
