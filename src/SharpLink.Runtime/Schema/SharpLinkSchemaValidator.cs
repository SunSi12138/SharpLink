namespace SharpLink.Runtime;

/// <summary>
/// Strictly validates pure-data <see cref="SharpLinkContractSchema"/> graphs fail-closed (RFC-003 §3.2):
/// enforces byte limits, type/method counts, known type kinds, bounded nesting depth, and cycle rejection.
/// </summary>
internal static class SharpLinkSchemaValidator
{
    public static void Validate(
        SharpLinkContractSchema schema,
        SharpLinkSchemaValidationOptions? options = null,
        int? serializedByteLength = null)
    {
        ArgumentNullException.ThrowIfNull(schema);
        var opts = options ?? new SharpLinkSchemaValidationOptions();

        if (serializedByteLength.HasValue && serializedByteLength.Value > opts.MaxSchemaBytes)
        {
            throw new SharpLinkException(
                SharpLinkErrorCode.ResourceExhausted,
                $"Contract schema size {serializedByteLength.Value} exceeds MaxSchemaBytes ({opts.MaxSchemaBytes}).");
        }

        if (string.IsNullOrWhiteSpace(schema.ContractName))
            throw ProtocolV2FrameParser.Violation("Contract schema name cannot be empty.");

        if (schema.Types is null || schema.Types.Count > opts.MaxTypes)
        {
            throw new SharpLinkException(
                SharpLinkErrorCode.ResourceExhausted,
                $"Contract schema type count exceeds MaxTypes ({opts.MaxTypes}).");
        }

        if (schema.Methods is null || schema.Methods.Count > opts.MaxMethods)
        {
            throw new SharpLinkException(
                SharpLinkErrorCode.ResourceExhausted,
                $"Contract schema method count exceeds MaxMethods ({opts.MaxMethods}).");
        }

        var typeCount = schema.Types.Count;
        for (var i = 0; i < typeCount; i++)
        {
            var t = schema.Types[i];
            if (string.IsNullOrWhiteSpace(t.Name))
                throw ProtocolV2FrameParser.Violation($"Schema type at index {i} has an empty name.");

            if (t.Kind is < SchemaTypeKind.Bool or > SchemaTypeKind.Nullable)
                throw ProtocolV2FrameParser.Violation($"Schema type '{t.Name}' uses unknown kind {(byte)t.Kind}.");

            if (t.Kind is SchemaTypeKind.Array or SchemaTypeKind.Nullable)
            {
                if ((uint)t.ElementTypeIndex >= (uint)typeCount)
                    throw ProtocolV2FrameParser.Violation($"Schema type '{t.Name}' references out-of-range element index {t.ElementTypeIndex}.");
            }
            else if (t.Kind == SchemaTypeKind.Struct)
            {
                var fields = t.Fields;
                if (fields is null)
                    throw ProtocolV2FrameParser.Violation($"Struct schema type '{t.Name}' must define a field list.");

                var seenNames = new HashSet<string>(StringComparer.Ordinal);
                for (var f = 0; f < fields.Count; f++)
                {
                    var field = fields[f];
                    if (field.Slot != f)
                        throw ProtocolV2FrameParser.Violation($"Struct '{t.Name}' field '{field.Name}' slot {field.Slot} is non-contiguous (expected {f}).");
                    if (string.IsNullOrWhiteSpace(field.Name) || !seenNames.Add(field.Name))
                        throw ProtocolV2FrameParser.Violation($"Struct '{t.Name}' contains an empty or duplicate field name '{field.Name}'.");
                    if ((uint)field.TypeIndex >= (uint)typeCount)
                        throw ProtocolV2FrameParser.Violation($"Struct '{t.Name}' field '{field.Name}' references invalid type index {field.TypeIndex}.");
                }
            }
        }

        // Cycle detection and maximum nesting depth enforcement via 3-color DFS (0=unvisited, 1=visiting, 2=done).
        var color = new byte[typeCount];
        var depthMemo = new int[typeCount];
        for (var i = 0; i < typeCount; i++)
        {
            var depth = ComputeDepthOrThrow(schema.Types, i, color, depthMemo, opts.MaxNestingDepth);
            if (depth > opts.MaxNestingDepth)
            {
                throw new SharpLinkException(
                    SharpLinkErrorCode.ResourceExhausted,
                    $"Schema type '{schema.Types[i].Name}' exceeds MaxNestingDepth ({opts.MaxNestingDepth}).");
            }
        }

        var methodNames = new HashSet<string>(StringComparer.Ordinal);
        for (var m = 0; m < schema.Methods.Count; m++)
        {
            var method = schema.Methods[m];
            if (string.IsNullOrWhiteSpace(method.Name) || !methodNames.Add(method.Name))
                throw ProtocolV2FrameParser.Violation($"Schema method '{method.Name}' is empty or duplicated.");
            if (method.RequestTypeIndex >= typeCount || method.RequestTypeIndex < -1)
                throw ProtocolV2FrameParser.Violation($"Schema method '{method.Name}' has invalid RequestTypeIndex.");
            if (method.ResponseTypeIndex >= typeCount || method.ResponseTypeIndex < -1)
                throw ProtocolV2FrameParser.Violation($"Schema method '{method.Name}' has invalid ResponseTypeIndex.");
        }
    }

    private static int ComputeDepthOrThrow(
        IReadOnlyList<SchemaTypeDescriptor> types,
        int index,
        byte[] color,
        int[] depthMemo,
        int maxDepth)
    {
        if (color[index] == 2)
            return depthMemo[index];
        if (color[index] == 1)
            throw ProtocolV2FrameParser.Violation($"Cyclic type reference detected involving '{types[index].Name}'.");

        color[index] = 1;
        var t = types[index];
        var maxChild = 0;
        if (t.Kind is SchemaTypeKind.Array or SchemaTypeKind.Nullable)
        {
            maxChild = ComputeDepthOrThrow(types, t.ElementTypeIndex, color, depthMemo, maxDepth);
        }
        else if (t.Kind == SchemaTypeKind.Struct && t.Fields is { Count: > 0 } fields)
        {
            for (var i = 0; i < fields.Count; i++)
            {
                var childDepth = ComputeDepthOrThrow(types, fields[i].TypeIndex, color, depthMemo, maxDepth);
                if (childDepth > maxChild)
                    maxChild = childDepth;
            }
        }

        var totalDepth = 1 + maxChild;
        if (totalDepth > maxDepth)
        {
            throw new SharpLinkException(
                SharpLinkErrorCode.ResourceExhausted,
                $"Schema type '{t.Name}' nesting depth {totalDepth} exceeds MaxNestingDepth ({maxDepth}).");
        }

        color[index] = 2;
        depthMemo[index] = totalDepth;
        return totalDepth;
    }
}
