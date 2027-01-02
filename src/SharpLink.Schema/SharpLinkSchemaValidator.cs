using System.Globalization;
using K = SharpLink.Schema.SchemaTypeKind;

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
        if (types.Count > Math.Min(options.MaxTypes, Defaults.MaxTypes) ||
            schema.Methods.Count > Math.Min(options.MaxMethods, Defaults.MaxMethods))
            throw Limit("Schema type or method count exceeds the configured limit.");

        for (var typeIndex = 0; typeIndex < types.Count; typeIndex++)
        {
            var t = types[typeIndex];
            if (string.IsNullOrWhiteSpace(t.Name) || t.Kind is < K.Bool or > K.BuiltInNullable)
                throw InvalidAt($"types[{typeIndex}]", "Missing type name or unknown schema type kind.");

            var map = t.Kind is K.Map or K.GeneratedMap;
            var element = map || t.Kind is K.Array or K.GeneratedArray or K.Nullable or
                K.GeneratedNullable or K.BuiltInNullable or K.Enum;
            var composite = t.Kind is K.Struct or K.Arguments or K.GeneratedStruct or K.GeneratedClass;
            if ((element ? !Valid(t.ElementTypeIndex) : t.ElementTypeIndex != -1) ||
                (map ? !Valid(t.KeyTypeIndex) : t.KeyTypeIndex != -1) ||
                composite != (t.Fields is not null))
                throw InvalidAt($"types[{typeIndex}]", $"Invalid references for '{t.Name}'.");
            if (map && types[t.KeyTypeIndex].Kind != (t.Kind == K.Map ? K.String : K.GeneratedString))
                throw InvalidAt($"types[{typeIndex}]", "Map keys must use the matching string codec.");
            if (t.ElementNullable && t.Kind is not (K.Array or K.GeneratedArray or K.Map or K.GeneratedMap))
                throw InvalidAt($"types[{typeIndex}]", "Only collection elements can have an element nullability annotation.");
            if (element && types[t.ElementTypeIndex].Kind == K.Arguments)
                throw InvalidAt($"types[{typeIndex}]", "An RPC parameter vector cannot be a nested value.");
            if (t.Kind == K.Struct && t.Fields!.Count > 249)
                throw InvalidAt($"types[{typeIndex}]", "SharpPack objects can have at most 249 fields.");
            if (t.Fields is not null)
                ValidateFields(t.Fields, t.Kind, typeIndex);
            if (t.Kind == K.Enum && types[t.ElementTypeIndex].Kind is not
                (K.Int8 or K.UInt8 or K.Int16 or K.UInt16 or K.Int32 or K.UInt32 or K.Int64 or K.UInt64))
                throw InvalidAt($"types[{typeIndex}]", "An enum must reference a fixed integer.");
            if (t.IsPortable && t.Kind is K.DotNetDateTime or K.DotNetGuid)
                throw InvalidAt($"types[{typeIndex}]", "CLR-specific scalar representations cannot be marked portable.");
        }

        // Check the current path before descending. Memoized depths still contribute to longer paths.
        var maxDepth = Math.Min(options.MaxNestingDepth, Defaults.MaxNestingDepth);
        var depths = new int[types.Count];
        for (var i = 0; i < types.Count; i++)
            Visit(i, 1);
        foreach (var t in types)
        {
            if (t.Kind is K.Nullable or K.BuiltInNullable && FixedSize(types, t.ElementTypeIndex) == 0)
                throw Invalid("Fixed nullable values require a scalar element.");
        }

        if (schema.Enums is { } declarations)
        {
            var indices = new HashSet<int>();
            for (var i = 0; i < declarations.Count; i++)
            {
                var entry = declarations[i];
                if (!Valid(entry.TypeIndex) || types[entry.TypeIndex].Kind != K.Enum ||
                    !indices.Add(entry.TypeIndex))
                    throw InvalidAt($"enums[{i}].typeIndex", "Invalid enum declaration or duplicate type index.");
                if (entry.Members is null)
                    throw InvalidAt($"enums[{i}].members", "Missing enum members.");
                var kind = types[types[entry.TypeIndex].ElementTypeIndex].Kind;
                var members = new HashSet<string>(StringComparer.Ordinal);
                for (var j = 0; j < entry.Members.Count; j++)
                {
                    var member = entry.Members[j];
                    if (string.IsNullOrWhiteSpace(member.Name) || !members.Add(member.Name))
                        throw InvalidAt($"enums[{i}].members[{j}].name", "Invalid or duplicate enum member name.");
                    if (!ValidEnumValue(member.Value, kind))
                        throw InvalidAt($"enums[{i}].members[{j}].value", "Invalid enum member integral value.");
                }
            }
        }

        var names = new HashSet<string>(StringComparer.Ordinal);
        var ids = new HashSet<long>();
        RpcSchemaShape? shapes = null;
        for (var index = 0; index < schema.Methods.Count; index++)
        {
            var method = schema.Methods[index];
            if (string.IsNullOrWhiteSpace(method.Name) || !names.Add(method.Name) || !ids.Add(method.MethodId))
                throw InvalidMethod(index, "Empty or duplicate contract method name or ID.");
            if (method.RequestTypeIndex != -1 && !Valid(method.RequestTypeIndex) ||
                method.ResponseTypeIndex != -1 && !Valid(method.ResponseTypeIndex))
                throw InvalidMethod(index, $"Invalid method type index for '{method.Name}'.");
            if (method.Kind > SchemaMethodKind.NamedStream ||
                (method.Kind == SchemaMethodKind.OneWay && !method.IsOneWay) ||
                (method.IsOneWay && (method.ResponseTypeIndex != -1 ||
                    method.Kind is not (SchemaMethodKind.Unary or SchemaMethodKind.OneWay))))
                throw InvalidMethod(index, $"Invalid invocation shape for '{method.Name}'.");
            if (method.ResponseTypeIndex < 0 &&
                (method.ResponseNullable || method.Kind is SchemaMethodKind.ServerStream or SchemaMethodKind.Duplex))
                throw InvalidMethod(index, "A nullable or streamed response must declare an item type.");
            if (method.IsIdempotent && (method.Kind != SchemaMethodKind.Unary || method.IsOneWay))
                throw InvalidMethod(index, "Only unary methods may be idempotent.");
            if (method.ResponseTypeIndex >= 0 && types[method.ResponseTypeIndex].Kind == K.Arguments)
                throw InvalidMethod(index, "An RPC parameter vector cannot be a response.");
            if (method.Streams is not null)
                ValidateFields(method.Streams, K.Unknown, index);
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
                throw InvalidMethod(index, $"Invalid method policy or return shape for '{method.Name}'.");
            if (method.ParameterLayout is { } layout)
            {
                if (method.RequestTypeIndex < 0 || types[method.RequestTypeIndex].Kind != K.Arguments || inputCount == 0)
                    throw InvalidMethod(index, "Only mixed stream and value arguments use a parameter layout.");
                var values = 0;
                var streams = 0;
                foreach (var part in layout)
                    if (part == 's') streams++;
                    else if (part == 'v') values++;
                    else throw InvalidMethod(index, "Unknown parameter kind.");
                if (streams != inputCount || values != types[method.RequestTypeIndex].Fields!.Count)
                    throw InvalidMethod(index, "Parameter layout does not match the declared input counts.");
            }
            if (!streamCountValid || (method.StreamParameterName is not null &&
                (inputCount != 1 || method.Streams![0].Name != method.StreamParameterName)))
                throw InvalidMethod(index, $"Stream declarations do not match the invocation shape of '{method.Name}'.");

            if (method.CodecIdentity is { } codec)
            {
                if (codec.Length != 32 || codec.AsSpan().ContainsAnyExcept("0123456789abcdef"))
                    throw InvalidMethod(index, "Invalid method codec identity.");
                shapes ??= new RpcSchemaShape(types);
                var signature = shapes.Signature(method, codec);
                if (ulong.Parse(signature.AsSpan(0, 16), NumberStyles.HexNumber, CultureInfo.InvariantCulture)
                    != method.SignatureHash)
                    throw InvalidMethod(index, $"Reconstructed signature differs from the advertised signature of {method.Name}.");
            }
        }

        bool Valid(int index) => (uint)index < (uint)types.Count;

        int Visit(int index, int level)
        {
            if (depths[index] < 0)
                throw Invalid($"Cyclic reference to '{types[index].Name}'.");
            if (level > maxDepth)
                throw Limit("Schema exceeds MaxNestingDepth.");
            if (depths[index] > 0)
                return depths[index];

            depths[index] = -1;
            var t = types[index];
            if (t.IsPortable)
            {
                if (t.ElementTypeIndex >= 0 && !types[t.ElementTypeIndex].IsPortable ||
                    t.KeyTypeIndex >= 0 && !types[t.KeyTypeIndex].IsPortable)
                    throw Invalid("Portable types cannot depend on non-portable elements or keys.");
                if (t.Fields is not null)
                    foreach (var field in t.Fields)
                        if (!types[field.TypeIndex].IsPortable)
                            throw Invalid("Portable types cannot contain non-portable fields.");
            }
            var maxChild = 0;
            if (t.ElementTypeIndex >= 0) maxChild = Visit(t.ElementTypeIndex, level + 1);
            if (t.KeyTypeIndex >= 0) maxChild = Math.Max(maxChild, Visit(t.KeyTypeIndex, level + 1));
            if (t.Fields is not null)
                foreach (var field in t.Fields)
                    maxChild = Math.Max(maxChild, Visit(field.TypeIndex, level + 1));
            if (maxChild >= maxDepth)
                throw Limit("Schema exceeds MaxNestingDepth.");
            return depths[index] = maxChild + 1;
        }

        void ValidateFields(IReadOnlyList<SchemaFieldDescriptor> fields, K kind, int owner)
        {
            SharpLinkException InvalidField(int slot, string message) =>
                InvalidAt(kind == K.Unknown ? $"methods[{owner}].streams[{slot}]" : $"types[{owner}].fields[{slot}]", message);

            var memberNames = new HashSet<string>(StringComparer.Ordinal);
            var tagged = kind is K.GeneratedClass or K.GeneratedStruct;
            var memberIds = tagged ? new HashSet<uint>() : null;
            for (var i = 0; i < fields.Count; i++)
            {
                var f = fields[i];
                if (f.Slot != i || string.IsNullOrWhiteSpace(f.Name) || !memberNames.Add(f.Name) || !Valid(f.TypeIndex))
                    throw InvalidField(i, $"Invalid schema field in slot {i}.");
                if (tagged ? f.FieldId is 0 or > 0x1FFF_FFFF || !memberIds!.Add(f.FieldId) : f.FieldId != 0)
                    throw InvalidField(i, $"Invalid field ID for '{f.Name}'.");
                if (types[f.TypeIndex].Kind == K.Arguments)
                    throw InvalidField(i, "An RPC parameter vector cannot be a nested field.");
                if (f.IsRequired && !tagged)
                    throw InvalidField(i, "Required presence is only valid on tagged members.");
                if (kind is K.Struct or K.Unknown && f.IsLengthDelimited)
                    throw InvalidField(i, $"Unexpected length prefix for '{f.Name}'.");
            }
        }
    }

    private static bool ValidEnumValue(string text, K kind)
    {
        if (text is not { Length: > 0 and <= 20 } ||
            !Int128.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value) ||
            value.ToString(CultureInfo.InvariantCulture) != text)
            return false;
        return kind switch
        {
            K.Int8 => value >= sbyte.MinValue && value <= sbyte.MaxValue,
            K.UInt8 => value >= 0 && value <= byte.MaxValue,
            K.Int16 => value >= short.MinValue && value <= short.MaxValue,
            K.UInt16 => value >= 0 && value <= ushort.MaxValue,
            K.Int32 => value >= int.MinValue && value <= int.MaxValue,
            K.UInt32 => value >= 0 && value <= uint.MaxValue,
            K.Int64 => value >= long.MinValue && value <= long.MaxValue,
            K.UInt64 => value >= 0 && value <= ulong.MaxValue,
            _ => false
        };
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

    private static SharpLinkException InvalidMethod(int index, string message) =>
        InvalidAt($"methods[{index}]", message);

    private static SharpLinkException InvalidAt(string path, string message)
    {
        var error = Invalid(message);
        error.Data["SchemaPath"] = path;
        return error;
    }

    private static SharpLinkException Invalid(string message) => new(SharpLinkErrorCode.ProtocolViolation, message);
    private static SharpLinkException Limit(string message) => new(SharpLinkErrorCode.ResourceExhausted, message);
}
