namespace SharpLink.Schema;

/// <summary>Checks contracts and individual methods against the Protocol v4 Portable Wire Profile.</summary>
public static class SharpLinkPortableWireProfile
{
    /// <summary>
    /// Validates the entire schema, including unreferenced type entries. Throws Unimplemented for an
    /// extension or an explicitly nonportable type. No application types or codecs are loaded.
    /// </summary>
    public static void Validate(SharpLinkContractSchema schema, SharpLinkSchemaValidationOptions? options = null)
    {
        SharpLinkSchemaValidator.Validate(schema, options);
        var visited = new bool[schema.Types.Count];
        foreach (var method in schema.Methods)
            VisitMethod(schema.Types, method, visited);
        for (var i = 0; i < visited.Length; i++)
            if (!visited[i]) Check(schema.Types, i, $"types[{i}]");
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

            VisitMethod(schema.Types, method, new bool[schema.Types.Count]);
            return;
        }

        throw new SharpLinkException(SharpLinkErrorCode.NotFound, $"No method with ID {methodId} in the contract.");
    }

    private static void VisitMethod(IReadOnlyList<SchemaTypeDescriptor> types, SchemaMethodDescriptor method,
        bool[] visited)
    {
        Visit(method.RequestTypeIndex, $"{method.Name}.request");
        Visit(method.ResponseTypeIndex, $"{method.Name}.response");
        if (method.Streams is not null)
            foreach (var stream in method.Streams)
                Visit(stream.TypeIndex, $"{method.Name}.streams[{stream.Name}]");

        void Visit(int index, string path)
        {
            if (index < 0 || visited[index]) return;
            visited[index] = true;
            var type = types[index];
            if (type.KeyTypeIndex >= 0) Visit(type.KeyTypeIndex, path + ".key");
            if (type.ElementTypeIndex >= 0) Visit(type.ElementTypeIndex, path + ".element");
            if (type.Fields is not null)
                foreach (var field in type.Fields)
                    Visit(field.TypeIndex, path + "." + field.Name);
            // Portable flags propagate up the graph. Identify the actual failing leaf first.
            Check(types, index, path);
        }
    }

    private static void Check(IReadOnlyList<SchemaTypeDescriptor> types, int index, string path)
    {
        var shape = new WireShape(types, index);
        if (!shape.IsPortable)
            throw new SharpLinkException(SharpLinkErrorCode.Unimplemented,
                $"Type '{shape.Descriptor.Name}' ({shape.Descriptor.Kind}) at {path} is outside the Portable Wire Profile.");
    }
}
