using K = SharpLink.Abstractions.SchemaTypeKind;

namespace SharpLink.Schema;

/// <summary>Validates contract IR envelopes, method signatures and acyclic wire type graphs.</summary>
public static class SharpLinkSchemaValidator
{
    internal static readonly SharpLinkSchemaValidationOptions Defaults = new();

    /// <summary>Checks declared limits and actual encoded size even for manually constructed schemas.</summary>
    public static void Validate(SharpLinkContractSchema schema, SharpLinkSchemaValidationOptions? options = null,
        int? serializedByteLength = null)
    {
        options ??= Defaults;
        if (serializedByteLength.HasValue)
            SharpLinkSchemaCodec.CheckSize(serializedByteLength.Value, options);
        _ = SharpLinkSchemaCodec.Encode(schema, options);
    }

    internal static void ValidateGraph(SharpLinkContractSchema schema, SharpLinkSchemaValidationOptions options)
    {
        ArgumentNullException.ThrowIfNull(schema);
        if (string.IsNullOrWhiteSpace(schema.ContractName) || schema.Namespace is null || schema.AssemblyName is null || schema.Version is null ||
            schema.Types is null || schema.Methods is null)
            throw Invalid("Missing contract schema metadata.");
        var types = schema.Types;
        if (types.Count > options.MaxTypes || schema.Methods.Count > options.MaxMethods)
            throw Limit("Schema type or method count exceeds the configured limit.");

        foreach (var t in types)
        {
            if (string.IsNullOrWhiteSpace(t.Name) || t.Kind is < K.Bool or > K.BuiltInNullable)
                throw Invalid("Missing type name or unknown schema type kind.");

            var map = t.Kind is K.Map or K.GeneratedMap;
            var element = map || t.Kind is K.Array or K.GeneratedArray or K.Nullable or
                K.GeneratedNullable or K.BuiltInNullable or K.Enum;
            var composite = t.Kind is K.Struct or K.Arguments or K.GeneratedStruct or K.GeneratedClass;
            if ((element ? !Valid(t.ElementTypeIndex) : t.ElementTypeIndex != -1) ||
                (map ? !Valid(t.KeyTypeIndex) : t.KeyTypeIndex != -1) ||
                composite != (t.Fields is not null))
                throw Invalid($"Invalid references for '{t.Name}'.");
            if (map && types[t.KeyTypeIndex].Kind != (t.Kind == K.Map ? K.String : K.GeneratedString))
                throw Invalid("Map keys must use the matching string codec.");
            if (t.ElementNullable && t.Kind is not (K.Array or K.GeneratedArray or K.Map or K.GeneratedMap))
                throw Invalid("Only collection elements can have an element nullability annotation.");
            if (element && types[t.ElementTypeIndex].Kind == K.Arguments)
                throw Invalid("An RPC parameter vector cannot be a nested value.");
            if (t.Kind == K.Struct && t.Fields!.Count > 249)
                throw Invalid("SharpPack objects can have at most 249 fields.");
            if (t.Fields is not null)
                ValidateFields(t.Fields, t.Kind);
            if (t.Kind == K.Enum && types[t.ElementTypeIndex].Kind is not
                (K.Int8 or K.UInt8 or K.Int16 or K.UInt16 or K.Int32 or K.UInt32 or K.Int64 or K.UInt64))
                throw Invalid("An enum must reference a fixed integer.");
            if (t.IsPortable && t.Kind is K.DotNetDateTime or K.DotNetGuid)
                throw Invalid("CLR-specific scalar representations cannot be marked portable.");
        }

        // Check the current path before descending. Memoized depths still contribute to longer paths.
        var depths = new int[types.Count];
        for (var i = 0; i < types.Count; i++)
            Visit(i, 1);
        foreach (var t in types)
        {
            if (t.Kind is K.Nullable or K.BuiltInNullable && FixedSize(types, t.ElementTypeIndex) == 0)
                throw Invalid("Fixed nullable values require a scalar element.");
        }

        var names = new HashSet<string>(StringComparer.Ordinal);
        var ids = new HashSet<long>();
        foreach (var method in schema.Methods)
        {
            if (string.IsNullOrWhiteSpace(method.Name) || !names.Add(method.Name) || !ids.Add(method.MethodId))
                throw Invalid("Empty or duplicate contract method name or ID.");
            if (method.RequestTypeIndex != -1 && !Valid(method.RequestTypeIndex) ||
                method.ResponseTypeIndex != -1 && !Valid(method.ResponseTypeIndex))
                throw Invalid($"Invalid method type index for '{method.Name}'.");
            if (method.Kind > SchemaMethodKind.NamedStream ||
                (method.Kind == SchemaMethodKind.OneWay && !method.IsOneWay) ||
                (method.IsOneWay && (method.ResponseTypeIndex != -1 ||
                    method.Kind is not (SchemaMethodKind.Unary or SchemaMethodKind.OneWay))))
                throw Invalid($"Invalid invocation shape for '{method.Name}'.");
            if (method.ResponseTypeIndex >= 0 && types[method.ResponseTypeIndex].Kind == K.Arguments)
                throw Invalid("An RPC parameter vector cannot be a response.");
            if (method.Streams is not null)
                ValidateFields(method.Streams, K.Unknown);
            var inputCount = method.Streams?.Count ?? 0;
            var streamCountValid = method.Kind switch
            {
                SchemaMethodKind.ClientStream or SchemaMethodKind.Duplex => inputCount == 1,
                SchemaMethodKind.NamedStream => inputCount > 0,
                SchemaMethodKind.OneWay => true,
                _ => inputCount == 0
            };
            if ((method.TimeoutTicks is { } ticks && (!method.HasTimeoutAttribute || ticks <= 0)) ||
                (method.HasStreamResponse && (method.Kind != SchemaMethodKind.NamedStream || method.ResponseTypeIndex < 0)))
                throw Invalid($"Invalid method policy or return shape for '{method.Name}'.");
            if (method.ParameterLayout is { } layout)
            {
                if (method.RequestTypeIndex < 0 || types[method.RequestTypeIndex].Kind != K.Arguments || inputCount == 0)
                    throw Invalid("Only mixed stream and value arguments use a parameter layout.");
                var values = 0;
                var streams = 0;
                foreach (var part in layout)
                    if (part == 's') streams++;
                    else if (part == 'v') values++;
                    else throw Invalid("Unknown parameter kind.");
                if (streams != inputCount || values != types[method.RequestTypeIndex].Fields!.Count)
                    throw Invalid("Parameter layout does not match the declared input counts.");
            }
            if (!streamCountValid || (method.StreamParameterName is not null &&
                (inputCount != 1 || method.Streams![0].Name != method.StreamParameterName)))
                throw Invalid($"Stream declarations do not match the invocation shape of '{method.Name}'.");
        }

        bool Valid(int index) => (uint)index < (uint)types.Count;

        int Visit(int index, int level)
        {
            if (depths[index] < 0)
                throw Invalid($"Cyclic reference to '{types[index].Name}'.");
            if (level > options.MaxNestingDepth)
                throw Limit("Schema exceeds MaxNestingDepth.");
            if (depths[index] > 0)
                return depths[index];

            depths[index] = -1;
            var t = types[index];
            var maxChild = 0;
            if (t.ElementTypeIndex >= 0) maxChild = Visit(t.ElementTypeIndex, level + 1);
            if (t.KeyTypeIndex >= 0) maxChild = Math.Max(maxChild, Visit(t.KeyTypeIndex, level + 1));
            if (t.Fields is not null)
                foreach (var field in t.Fields)
                    maxChild = Math.Max(maxChild, Visit(field.TypeIndex, level + 1));
            if (maxChild >= options.MaxNestingDepth)
                throw Limit("Schema exceeds MaxNestingDepth.");
            return depths[index] = maxChild + 1;
        }

        void ValidateFields(IReadOnlyList<SchemaFieldDescriptor> fields, K kind)
        {
            var memberNames = new HashSet<string>(StringComparer.Ordinal);
            var tagged = kind is K.GeneratedClass or K.GeneratedStruct;
            var memberIds = tagged ? new HashSet<uint>() : null;
            for (var i = 0; i < fields.Count; i++)
            {
                var f = fields[i];
                if (f.Slot != i || string.IsNullOrWhiteSpace(f.Name) || !memberNames.Add(f.Name) || !Valid(f.TypeIndex))
                    throw Invalid($"Invalid schema field in slot {i}.");
                if (tagged ? f.FieldId is 0 or > 0x1FFF_FFFF || !memberIds!.Add(f.FieldId) : f.FieldId != 0)
                    throw Invalid($"Invalid field ID for '{f.Name}'.");
                if (types[f.TypeIndex].Kind == K.Arguments)
                    throw Invalid("An RPC parameter vector cannot be a nested field.");
                if (f.IsRequired && !tagged)
                    throw Invalid("Required presence is only valid on tagged members.");
                if (kind is K.Struct or K.Unknown && f.IsLengthDelimited)
                    throw Invalid($"Unexpected length prefix for '{f.Name}'.");
            }
        }
    }

    internal static int FixedSize(IReadOnlyList<SchemaTypeDescriptor> types, int index)
    {
        var type = types[index];
        var kind = type.Kind == K.Enum ? types[type.ElementTypeIndex].Kind : type.Kind;
        return kind switch
        {
            K.Bool or K.Int8 or K.UInt8 => 1,
            K.Int16 or K.UInt16 => 2,
            K.Int32 or K.UInt32 or K.Float32 => 4,
            K.Int64 or K.UInt64 or K.Float64 or K.Timestamp or K.DotNetDateTime => 8,
            K.Uuid or K.DotNetGuid => 16,
            _ => 0
        };
    }

    private static SharpLinkException Invalid(string message) => new(SharpLinkErrorCode.ProtocolViolation, message);
    private static SharpLinkException Limit(string message) => new(SharpLinkErrorCode.ResourceExhausted, message);
}
