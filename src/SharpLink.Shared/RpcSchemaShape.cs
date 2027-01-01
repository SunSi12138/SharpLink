using System;
using System.Collections.Generic;
using System.Globalization;
#if !SHARPLINK_GENERATOR
using System.Security.Cryptography;
using System.Text;
using SharpLink.Schema;
#endif

namespace SharpLink;

// The method binding includes both the final CLR codec choices and the use-site
// schema. Table offsets are deliberately excluded. Filtering other methods and
// compacting the type table must leave each visible method's binding unchanged.
internal sealed class RpcSchemaShape
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    private static string Flag(bool value) => value ? "1" : "0";

    internal static List<string> BeginType(string name, int kind, bool portable, bool elementNullable,
        string element, string key) =>
        ["type/v1", name, kind.ToString(Invariant), Flag(portable), Flag(elementNullable), element, key];

    internal static List<string> BeginMethod(long id, string name, int kind, bool oneWay, bool idempotent,
        string? streamName, bool cancellable, bool hasTimeout, long? ticks, string? layout,
        bool streamResponse, bool responseNullable, string request, string response) =>
    [
        "shape/v1", id.ToString(Invariant), name, kind.ToString(Invariant), Flag(oneWay), Flag(idempotent),
        streamName ?? "", Flag(cancellable), Flag(hasTimeout), ticks?.ToString(Invariant) ?? "",
        layout ?? "", Flag(streamResponse), Flag(responseNullable), request, response
    ];

    internal static void AddField(List<string> parts, int slot, string name, string type, uint fieldId,
        bool nullable, bool lengthDelimited, bool required, bool wire)
    {
        parts.Add(slot.ToString(Invariant));
        parts.Add(name);
        parts.Add(type);
        parts.Add(fieldId.ToString(Invariant));
        // A tagged, optional reference annotation changes the projected API
        // but not the shared CLR codec's null policy. Keep it in the method
        // signature. The assembly wire identity records only enforced nulls.
        parts.Add(Flag(nullable && (!wire || fieldId == 0 || required)));
        parts.Add(Flag(lengthDelimited));
        parts.Add(Flag(required));
    }

    internal static string[] Bind(string codecIdentity, string shape) => ["method/v3", codecIdentity, shape];

#if !SHARPLINK_GENERATOR
    private readonly IReadOnlyList<SchemaTypeDescriptor> _types;
    private readonly string?[] _cache;
    private readonly bool _wire;

    // Construct only after validating the DAG and its depth bound. Compute one
    // digest per reachable node, even for shared subgraphs with many paths.
    internal RpcSchemaShape(IReadOnlyList<SchemaTypeDescriptor> types, bool wire = false)
    {
        _types = types;
        _wire = wire;
        _cache = new string?[types.Count];
    }

    internal string Signature(SchemaMethodDescriptor method, string codecIdentity)
    {
        var parts = BeginMethod(method.MethodId, method.Name, (int)method.Kind, method.IsOneWay,
            method.IsIdempotent, method.StreamParameterName, method.HasCancellationToken,
            method.HasTimeoutAttribute, method.TimeoutTicks, method.ParameterLayout, method.HasStreamResponse,
            method.ResponseNullable, TypeHash(method.RequestTypeIndex), TypeHash(method.ResponseTypeIndex));
        AddFields(parts, method.Streams);
        return Hash(Bind(codecIdentity, Hash(parts)));
    }

    private string TypeHash(int index)
    {
        if (index < 0) return "";
        if (_cache[index] is { } value) return value;
        var type = _types[index];
        var parts = BeginType(type.Name, (int)type.Kind, type.IsPortable, type.ElementNullable,
            TypeHash(type.ElementTypeIndex), TypeHash(type.KeyTypeIndex));
        AddFields(parts, type.Fields);
        return _cache[index] = Hash(parts);
    }

    private void AddFields(List<string> parts, IReadOnlyList<SchemaFieldDescriptor>? fields)
    {
        if (fields is null) return;
        foreach (var field in fields)
            AddField(parts, field.Slot, field.Name, TypeHash(field.TypeIndex), field.FieldId,
                field.IsNullable, field.IsLengthDelimited, field.IsRequired, _wire);
    }

    internal static string Hash(IEnumerable<string> parts)
    {
        var canonical = new StringBuilder();
        foreach (var part in parts)
            canonical.Append(part.Length.ToString(Invariant)).Append(':').Append(part);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonical.ToString()));
        return Convert.ToHexStringLower(hash.AsSpan(0, 16));
    }
#endif
}
