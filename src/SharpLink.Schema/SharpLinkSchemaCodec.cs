using System.Text.Json;

namespace SharpLink.Schema;

/// <summary>Reads and writes the UTF-8 JSON contract IR without reflection or CLR type resolution.</summary>
public static class SharpLinkSchemaCodec
{
    // Only decoder-owned tables have immutable backing storage, including every nested field list.
    // This lets repeated invocations use the original validated depth and type limits.
    internal sealed class ValidatedTypeTable : System.Collections.ObjectModel.ReadOnlyCollection<SchemaTypeDescriptor>
    {
        // A long generic name need only be compared once, even for a million default items.
        private readonly bool[]? _immutableArrays;

        internal ValidatedTypeTable(SchemaTypeDescriptor[] types) : base(types)
        {
            for (var i = 0; i < types.Length; i++)
                if (ImmutableArraySchema.Matches(types, types[i]))
                    (_immutableArrays ??= new bool[types.Length])[i] = true;
        }

        internal bool IsImmutableArray(int index) => _immutableArrays?[index] == true;
    }

    /// <summary>Validates the schema and emits its canonical UTF-8 form, including all non-default annotations.</summary>
    public static byte[] Encode(SharpLinkContractSchema schema, SharpLinkSchemaValidationOptions? options = null)
    {
        options ??= new();
        SharpLinkSchemaValidator.ValidateGraph(schema, options);
        var buffer = new ArrayBufferWriter<byte>();
        Write(schema, buffer);
        CheckSize(buffer.WrittenCount, options);
        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>Decodes one complete, bounded schema, rejecting unknown members, duplicate keys and invalid references.</summary>
    public static SharpLinkContractSchema Decode(ReadOnlySpan<byte> utf8Json, SharpLinkSchemaValidationOptions? options = null)
    {
        options ??= new();
        CheckSize(utf8Json.Length, options);
        try
        {
            using var doc = JsonDocument.Parse(utf8Json.ToArray(),
                new JsonDocumentOptions { MaxDepth = 8, AllowDuplicateProperties = false });
            var root = doc.RootElement;
            Members(root, "contractName", "version", "contractId", "types", "methods", "namespace", "assemblyName", "assemblyHash", "enums");
            var types = root.GetProperty("types");
            var methods = root.GetProperty("methods");
            if (types.GetArrayLength() > Math.Min(options.MaxTypes, SharpLinkSchemaValidator.Defaults.MaxTypes) ||
                methods.GetArrayLength() > Math.Min(options.MaxMethods, SharpLinkSchemaValidator.Defaults.MaxMethods))
                throw Limit("Contract schema has too many types or methods.");

            var table = new SchemaTypeDescriptor[types.GetArrayLength()];
            var i = 0;
            foreach (var t in types.EnumerateArray())
            {
                Members(t, "name", "kind", "isPortable", "elementTypeIndex", "fields", "keyTypeIndex", "elementNullable");
                table[i++] = new SchemaTypeDescriptor(
                    Text(t, "name"), (SchemaTypeKind)t.GetProperty("kind").GetByte(),
                    Flag(t, "isPortable", true), Index(t, "elementTypeIndex"), Fields(t, "fields"),
                    Index(t, "keyTypeIndex"), Flag(t, "elementNullable"));
            }

            var routes = new SchemaMethodDescriptor[methods.GetArrayLength()];
            i = 0;
            foreach (var m in methods.EnumerateArray())
            {
                Members(m, "name", "methodId", "signatureHash", "requestTypeIndex", "responseTypeIndex",
                    "isOneWay", "kind", "isIdempotent", "streamParameterName", "streams", "responseNullable",
                    "hasCancellationToken", "hasTimeoutAttribute", "timeoutTicks", "parameterLayout", "hasStreamResponse", "codecIdentity");
                routes[i++] = new SchemaMethodDescriptor(
                    Text(m, "name"), m.GetProperty("methodId").GetInt64(), m.GetProperty("signatureHash").GetUInt64(),
                    m.GetProperty("requestTypeIndex").GetInt32(), m.GetProperty("responseTypeIndex").GetInt32(),
                    Flag(m, "isOneWay"), m.TryGetProperty("kind", out var kind) ? (SchemaMethodKind)kind.GetByte() : SchemaMethodKind.Unary,
                    Flag(m, "isIdempotent"), m.TryGetProperty("streamParameterName", out var stream) ? stream.GetString() : null,
                    Fields(m, "streams"), Flag(m, "responseNullable"),
                    Flag(m, "hasCancellationToken"), Flag(m, "hasTimeoutAttribute"),
                    m.TryGetProperty("timeoutTicks", out var ticks) ? ticks.GetInt64() : null,
                    m.TryGetProperty("parameterLayout", out _) ? Text(m, "parameterLayout") : null,
                    Flag(m, "hasStreamResponse"))
                {
                    CodecIdentity = m.TryGetProperty("codecIdentity", out _) ? Text(m, "codecIdentity") : null
                };
            }

            var result = new SharpLinkContractSchema(
                Text(root, "contractName"), Text(root, "version"), root.GetProperty("contractId").GetInt64(),
                new ValidatedTypeTable(table), Array.AsReadOnly(routes),
                root.TryGetProperty("namespace", out _) ? Text(root, "namespace") : "",
                root.TryGetProperty("assemblyName", out _) ? Text(root, "assemblyName") : "")
            {
                AssemblyHash = root.TryGetProperty("assemblyHash", out _) ? ReadHash(Text(root, "assemblyHash")) : default,
                Enums = ReadEnums(root, table.Length)
            };
            SharpLinkSchemaValidator.ValidateGraph(result, options);
            return result;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException or KeyNotFoundException)
        {
            throw new SharpLinkException(SharpLinkErrorCode.ProtocolViolation, "Invalid contract schema JSON.", error);
        }
    }

    private static RpcHash128 ReadHash(string value)
    {
        if (value.Length != 32 || value.AsSpan().ContainsAnyExcept("0123456789abcdef"))
            throw Invalid("Invalid assembly identity.");
        var result = new RpcHash128(Convert.ToUInt64(value[..16], 16), Convert.ToUInt64(value[16..], 16));
        return result.IsEmpty ? throw Invalid("Empty assembly identity.") : result;
    }

    internal static void CheckSize(int size, SharpLinkSchemaValidationOptions options)
    {
        if (size < 0)
            throw Invalid("Schema length cannot be negative.");
        var maxBytes = Math.Min(options.MaxSchemaBytes, SharpLinkSchemaValidator.Defaults.MaxSchemaBytes);
        if (size > maxBytes)
            throw Limit($"Contract schema exceeds MaxSchemaBytes ({maxBytes}).");
    }

    private static IReadOnlyList<SchemaFieldDescriptor>? Fields(JsonElement owner, string name)
    {
        if (!owner.TryGetProperty(name, out var fields) || fields.ValueKind == JsonValueKind.Null)
            return null;

        var result = new SchemaFieldDescriptor[fields.GetArrayLength()];
        var i = 0;
        foreach (var f in fields.EnumerateArray())
        {
            Members(f, "slot", "name", "typeIndex", "fieldId", "isNullable", "isLengthDelimited", "isRequired");
            result[i++] = new SchemaFieldDescriptor(
                f.GetProperty("slot").GetInt32(), Text(f, "name"), f.GetProperty("typeIndex").GetInt32(),
                f.TryGetProperty("fieldId", out var id) ? id.GetUInt32() : 0,
                Flag(f, "isNullable"), Flag(f, "isLengthDelimited"), Flag(f, "isRequired"));
        }
        return Array.AsReadOnly(result);
    }

    private static IReadOnlyList<SchemaEnumDescriptor>? ReadEnums(JsonElement root, int typeCount)
    {
        if (!root.TryGetProperty("enums", out var declarations)) return null;
        if (declarations.GetArrayLength() > typeCount) throw Invalid("Too many enum declarations.");
        var result = new SchemaEnumDescriptor[declarations.GetArrayLength()];
        var i = 0;
        foreach (var entry in declarations.EnumerateArray())
        {
            Members(entry, "typeIndex", "members");
            var members = entry.GetProperty("members");
            var values = new SchemaEnumMember[members.GetArrayLength()];
            var j = 0;
            foreach (var member in members.EnumerateArray())
            {
                Members(member, "name", "value");
                values[j++] = new(Text(member, "name"), Text(member, "value"));
            }
            result[i++] = new(entry.GetProperty("typeIndex").GetInt32(), Array.AsReadOnly(values));
        }
        return Array.AsReadOnly(result);
    }

    private static void Members(JsonElement element, params ReadOnlySpan<string> names)
    {
        foreach (var property in element.EnumerateObject())
            if (!names.Contains(property.Name))
                throw Invalid("Unknown contract schema member.");
    }

    private static string Text(JsonElement element, string name)
        => element.GetProperty(name).GetString() ?? throw Invalid($"Schema '{name}' must be a string.");

    private static bool Flag(JsonElement element, string name, bool fallback = false)
        => element.TryGetProperty(name, out var value) ? value.GetBoolean() : fallback;

    private static int Index(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) ? value.GetInt32() : -1;

    private static SharpLinkException Invalid(string message) => new(SharpLinkErrorCode.ProtocolViolation, message);
    private static SharpLinkException Limit(string message) => new(SharpLinkErrorCode.ResourceExhausted, message);

    private static void Write(SharpLinkContractSchema schema, IBufferWriter<byte> output)
    {
        using var w = new Utf8JsonWriter(output);
        w.WriteStartObject();
        w.WriteString("contractName", schema.ContractName);
        w.WriteString("version", schema.Version);
        w.WriteNumber("contractId", schema.ContractId);
        if (schema.Namespace.Length != 0) w.WriteString("namespace", schema.Namespace);
        if (schema.AssemblyName.Length != 0) w.WriteString("assemblyName", schema.AssemblyName);
        if (!schema.AssemblyHash.IsEmpty) w.WriteString("assemblyHash", schema.AssemblyHash.ToString());
        w.WriteStartArray("types");
        foreach (var t in schema.Types)
        {
            w.WriteStartObject();
            w.WriteString("name", t.Name);
            w.WriteNumber("kind", (byte)t.Kind);
            if (!t.IsPortable) w.WriteBoolean("isPortable", false);
            if (t.ElementTypeIndex != -1) w.WriteNumber("elementTypeIndex", t.ElementTypeIndex);
            if (t.KeyTypeIndex != -1) w.WriteNumber("keyTypeIndex", t.KeyTypeIndex);
            if (t.ElementNullable) w.WriteBoolean("elementNullable", true);
            WriteFields(w, "fields", t.Fields);
            w.WriteEndObject();
        }
        w.WriteEndArray();
        w.WriteStartArray("methods");
        foreach (var m in schema.Methods)
        {
            w.WriteStartObject();
            w.WriteString("name", m.Name);
            w.WriteNumber("methodId", m.MethodId);
            w.WriteNumber("signatureHash", m.SignatureHash);
            if (m.CodecIdentity is not null) w.WriteString("codecIdentity", m.CodecIdentity);
            w.WriteNumber("requestTypeIndex", m.RequestTypeIndex);
            w.WriteNumber("responseTypeIndex", m.ResponseTypeIndex);
            w.WriteBoolean("isOneWay", m.IsOneWay);
            w.WriteNumber("kind", (byte)m.Kind);
            if (m.IsIdempotent) w.WriteBoolean("isIdempotent", true);
            if (m.StreamParameterName is not null) w.WriteString("streamParameterName", m.StreamParameterName);
            if (m.ResponseNullable) w.WriteBoolean("responseNullable", true);
            if (m.HasCancellationToken) w.WriteBoolean("hasCancellationToken", true);
            if (m.HasTimeoutAttribute) w.WriteBoolean("hasTimeoutAttribute", true);
            if (m.TimeoutTicks is { } ticks) w.WriteNumber("timeoutTicks", ticks);
            if (m.ParameterLayout is not null) w.WriteString("parameterLayout", m.ParameterLayout);
            if (m.HasStreamResponse) w.WriteBoolean("hasStreamResponse", true);
            WriteFields(w, "streams", m.Streams);
            w.WriteEndObject();
        }
        w.WriteEndArray();
        if (schema.Enums is { } declarations)
        {
            w.WriteStartArray("enums");
            foreach (var entry in declarations)
            {
                w.WriteStartObject();
                w.WriteNumber("typeIndex", entry.TypeIndex);
                w.WriteStartArray("members");
                foreach (var member in entry.Members)
                {
                    w.WriteStartObject();
                    w.WriteString("name", member.Name);
                    w.WriteString("value", member.Value);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                w.WriteEndObject();
            }
            w.WriteEndArray();
        }
        w.WriteEndObject();
    }

    private static void WriteFields(Utf8JsonWriter w, string name, IReadOnlyList<SchemaFieldDescriptor>? fields)
    {
        if (fields is null) return;
        w.WriteStartArray(name);
        foreach (var field in fields)
        {
            w.WriteStartObject();
            w.WriteNumber("slot", field.Slot);
            w.WriteString("name", field.Name);
            w.WriteNumber("typeIndex", field.TypeIndex);
            if (field.FieldId != 0) w.WriteNumber("fieldId", field.FieldId);
            if (field.IsNullable) w.WriteBoolean("isNullable", true);
            if (field.IsLengthDelimited) w.WriteBoolean("isLengthDelimited", true);
            if (field.IsRequired) w.WriteBoolean("isRequired", true);
            w.WriteEndObject();
        }
        w.WriteEndArray();
    }
}
