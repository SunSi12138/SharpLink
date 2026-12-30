using K = SharpLink.Schema.SchemaTypeKind;

namespace SharpLink.Schema;

/// <summary>Checks contracts and individual methods against the Protocol v3 Portable Wire Profile.</summary>
public static class SharpLinkPortableWireProfile
{
    /// <summary>
    /// Validates the entire schema, including unreferenced type entries. Throws Unimplemented for an
    /// extension or an explicitly nonportable type. No application types or codecs are loaded.
    /// </summary>
    public static void Validate(SharpLinkContractSchema schema, SharpLinkSchemaValidationOptions? options = null)
    {
        SharpLinkSchemaValidator.Validate(schema, options);
        foreach (var type in schema.Types)
            Check(schema.Types, type);
    }

    /// <summary>
    /// Validates the schema structure and checks all wire types reachable from the selected method.
    /// This is useful for inspecting mixed catalogs. PortableOnly binding requires the entire contract.
    /// </summary>
    public static void ValidateMethod(SharpLinkContractSchema schema, long methodId,
        SharpLinkSchemaValidationOptions? options = null)
    {
        SharpLinkSchemaValidator.Validate(schema, options);
        foreach (var method in schema.Methods)
        {
            if (method.MethodId != methodId)
                continue;

            var visited = new bool[schema.Types.Count];
            Visit(method.RequestTypeIndex);
            Visit(method.ResponseTypeIndex);
            if (method.Streams is not null)
                foreach (var stream in method.Streams)
                    Visit(stream.TypeIndex);
            return;

            void Visit(int index)
            {
                if (index < 0 || visited[index])
                    return;
                visited[index] = true;
                var type = schema.Types[index];
                Check(schema.Types, type);
                Visit(type.KeyTypeIndex);
                Visit(type.ElementTypeIndex);
                if (type.Fields is not null)
                    foreach (var field in type.Fields)
                        Visit(field.TypeIndex);
            }
        }

        throw new SharpLinkException(SharpLinkErrorCode.NotFound, $"No method with ID {methodId} in the contract.");
    }

    private static void Check(IReadOnlyList<SchemaTypeDescriptor> types, SchemaTypeDescriptor type)
    {
        // Older manifests may omit isPortable even for generated CLR layouts.
        if (!type.IsPortable || type.Kind is < K.Bool or > K.Uuid || ImmutableArraySchema.Matches(types, type))
            throw new SharpLinkException(SharpLinkErrorCode.Unimplemented,
                $"Type '{type.Name}' ({type.Kind}) is outside the Portable Wire Profile.");
    }
}
