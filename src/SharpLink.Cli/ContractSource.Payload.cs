using System.Security.Cryptography;
using System.Text;
using SharpLink.Schema;
using K = SharpLink.Schema.SchemaTypeKind;

namespace SharpLink.Cli;

internal sealed partial class ContractSource
{
    private const string Utf16 = "string/content/utf16le/i32le-byte-length/v1";

    // Display includes nested reference annotations. CLR method IDs erase those annotations
    // while preserving Nullable<T>, and codec hashes describe the wire data independently.
    private sealed record Payload(
        string Source, string Identity, string Codec, bool Reference = false, bool Inline = false,
        bool NullableValue = false, string? Fixed = null, string? Physical = null, bool ManagedStruct = false)
    {
        public string Display(bool nullable)
        {
            Require(Reference || NullableValue == nullable, "Inconsistent value type nullability.");
            return Reference && nullable ? Source + "?" : Source;
        }
    }

    private Payload Resolve(int index, bool taggedNullableFixed = false)
    {
        try { return ResolveCore(index, taggedNullableFixed); }
        catch (InvalidDataException error)
        {
            error.Data["SchemaPath"] ??= $"types[{index}]";
            throw;
        }
    }

    private Payload ResolveCore(int index, bool taggedNullableFixed)
    {
        var type = schema.Types[index];
        // The native generator inlines a fixed enum member without selecting
        // a standalone Nullable<T> codec. Its schema can still say BuiltInNullable.
        // Guard each use before consulting the cache, including a later root
        // or collection element that shares the member's type index.
        if (type.Kind == K.BuiltInNullable && schema.Types[type.ElementTypeIndex].Kind == K.Enum)
            Require(taggedNullableFixed, "Inconsistent nullable codec.");
        if (_payloads.TryGetValue(index, out var known))
            return known;

        var payload = type.Kind switch
        {
            K.Bool => Scalar("bool", "bool", 1, "bool1"),
            K.Int8 => Scalar("sbyte", "i8", 1),
            K.UInt8 => Scalar("byte", "u8", 1),
            K.Int16 => Scalar("short", "i16", 2),
            K.UInt16 => Scalar("ushort", "u16", 2),
            K.Int32 => Scalar("int", "i32", 4),
            K.UInt32 => Scalar("uint", "u32", 4),
            K.Int64 => Scalar("long", "i64", 8),
            K.UInt64 => Scalar("ulong", "u64", 8),
            K.Float32 => Scalar("float", "f32", 4),
            K.Float64 => Scalar("double", "f64", 8),
            // Portable scalars use their codec for arguments and generated collection elements.
            K.Timestamp => Scalar("global::SharpLink.Abstractions.PortableTimestamp",
                "timestamp-utc-ticks-le", 8, inline: false) with
            { Physical = null },
            K.Uuid => Scalar("global::SharpLink.Abstractions.PortableUuid",
                "uuid-rfc4122", 16, inline: false) with
            { Physical = null },
            K.DotNetGuid => Scalar("global::System.Guid", "guid", 16, "guid128"),
            K.DotNetDateTime => Scalar("global::System.DateTime", "datetime", 8, "datetime64", inline: false),
            K.GeneratedString => new Payload("string", "string",
                Hash(["codec/v1", "framework", Utf16, "string/null/i32-minus-one/v1"]), Reference: true),
            K.BuiltInNullable or K.GeneratedNullable => Nullable(type),
            K.GeneratedMap => Dictionary(type),
            K.Bytes or K.Array or K.GeneratedArray => Collection(type),
            K.Struct => Sidecar(index, type),
            K.Enum => Enumeration(index, type),
            K.GeneratedClass or K.GeneratedStruct => Dto(type),
            _ => throw new InvalidDataException($"No verified C# declaration for schema kind {type.Kind}.")
        };
        Require(payload.Source.Replace("global::", "", StringComparison.Ordinal) == type.Name,
            "Declared CLR type name is inconsistent with its wire layout.");
        _payloads.Add(index, payload);
        return payload;
    }

    private static Payload Scalar(string source, string token, int size, string? physical = null, bool inline = true)
    {
        var width = size.ToString(Invariant);
        return new Payload(source, source.Replace("global::", "", StringComparison.Ordinal),
            Hash(["codec/v1", "framework", token + "/fixed" + width + "/v1"]),
            Inline: inline, Fixed: "fixed/v1:" + width + ":" + source, Physical: physical ?? token);
    }

    private Payload Nullable(SchemaTypeDescriptor type)
    {
        var item = Resolve(type.ElementTypeIndex);
        var builtin = type.Kind == K.BuiltInNullable;
        var enumeration = schema.Types[type.ElementTypeIndex].Kind == K.Enum;
        Require(!item.Reference && !item.NullableValue &&
            (enumeration ? item.Fixed is not null : builtin == (item.Fixed is not null)),
            "Inconsistent nullable codec.");
        var codec = builtin ? Hash(["codec/v1", "nullable", item.Codec])
            : Hash(["codec/v1", "collection", "Nullable", item.Codec]);
        return new Payload(item.Source + "?", item.Identity + "?", codec, NullableValue: true,
            Fixed: item.Fixed, ManagedStruct: item.ManagedStruct);
    }

    private Payload Dictionary(SchemaTypeDescriptor type)
    {
        const string root = "System.Collections.Generic.Dictionary";
        var key = Resolve(type.KeyTypeIndex);
        var value = Resolve(type.ElementTypeIndex);
        return new Payload($"global::{root}<string, {value.Display(type.ElementNullable)}>",
            $"{root}<string,{value.Identity}>",
            Hash(["codec/v1", "collection", "Dictionary", key.Codec, value.Codec]), Reference: true);
    }

    private Payload Collection(SchemaTypeDescriptor type)
    {
        var item = type.Kind == K.Bytes ? Scalar("byte", "u8", 1) : Resolve(type.ElementTypeIndex);
        var raw = type.Kind != K.GeneratedArray;
        Require(raw == (item.Physical is not null) && (type.Kind == K.Bytes || item.Identity != "byte"),
            "Unsupported collection encoding.");
        var element = item.Display(type.ElementNullable);
        var (root, kind, reference) = type.Name switch
        {
            var n when n.EndsWith("[]", StringComparison.Ordinal) => ("", "Array", true),
            var n when n.StartsWith("System.Collections.Generic.List<", StringComparison.Ordinal)
                => ("System.Collections.Generic.List", "List", true),
            var n when n.StartsWith("System.Memory<", StringComparison.Ordinal)
                => ("System.Memory", "Memory", false),
            var n when n.StartsWith("System.ReadOnlyMemory<", StringComparison.Ordinal)
                => ("System.ReadOnlyMemory", "ReadOnlyMemory", false),
            var n when n.StartsWith("System.Collections.Immutable.ImmutableArray<", StringComparison.Ordinal)
                => ("System.Collections.Immutable.ImmutableArray", "ImmutableArray", false),
            _ => throw new InvalidDataException("Unsupported collection declaration.")
        };
        var codec = raw ? Hash(["codec/v1", "collection", kind, "builtin-blit-element/v2|abi:little-endian",
                Hash(["physical/v1", "primitive", item.Physical!, ""])])
            : Hash(["codec/v1", "collection", kind, item.Codec]);
        return new Payload(root.Length == 0 ? element + "[]" : $"global::{root}<{element}>",
            root.Length == 0 ? item.Identity + "[]" : $"{root}<{item.Identity}>", codec, Reference: reference, ManagedStruct: !reference);
    }

    private Payload Dto(SchemaTypeDescriptor type)
    {
        Register(type.Name);
        var reference = type.Kind == K.GeneratedClass;
        var parts = new List<string> { "codec/v1", "dto", reference ? "ref" : "value" };
        var managed = false;
        foreach (var field in type.Fields!.OrderBy(f => f.FieldId))
        {
            var payload = Resolve(field.TypeIndex,
                taggedNullableFixed: field.IsNullable && !field.IsLengthDelimited);
            managed |= payload.Reference || payload.ManagedStruct;
            var kind = payload.Fixed is not null ? payload.NullableValue ? "NullableFixed" : "Fixed"
                : payload.Source == "string" ? "String" : "Complex";
            Require(field.IsLengthDelimited == (kind == "Complex"), "Inconsistent tagged field framing.");
            parts.Add(field.FieldId.ToString(Invariant));
            parts.Add(kind);
            parts.Add(field.IsRequired ? "required" : "optional");
            parts.Add(field.IsRequired && !field.IsNullable && payload.Reference
                ? "required-non-null-ref" : "no-required-reference-null-rejection");
            if (kind == "String")
            {
                parts.Add(Utf16);
                parts.Add("string/null/dto-wire-null/v1");
            }
            else
            {
                parts.Add(payload.Fixed ?? payload.Codec);
            }
        }
        // The generator would switch an all-unmanaged struct to an entirely different codec.
        Require(reference || managed, "A reconstructed tagged struct would become an unmanaged layout.");
        return new Payload("global::" + type.Name, type.Name, Hash(parts), Reference: reference, ManagedStruct: !reference);
    }

    // Mirrors RpcGenerator.RpcIdentity, CodecIdentity and DtoModels. Verify from the
    // proposed source model instead of trusting remote codec or method hash inputs.
    private static List<string> MethodParts(SchemaMethodDescriptor method, bool inputStream, bool outputStream, int count)
        => [
            "method/v1", method.MethodId.ToString(Invariant),
            outputStream ? inputStream ? "DuplexStreaming" : "ServerStreaming" :
                method.IsOneWay ? "OneWay" : inputStream ? "ClientStreaming" : "Unary",
            method.HasCancellationToken ? "cancellable" : "non-cancellable",
            method.IsIdempotent ? "idempotent" : "non-idempotent",
            method.HasTimeoutAttribute ? "timeout" : "no-timeout",
            method.TimeoutTicks?.ToString(Invariant) ?? "",
            count.ToString(Invariant)
        ];

    private static string Hash(IEnumerable<string> parts)
    {
        var canonical = new StringBuilder();
        foreach (var part in parts)
            canonical.Append(part.Length.ToString(Invariant)).Append(':').Append(part);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonical.ToString()));
        return Convert.ToHexStringLower(hash.AsSpan(0, 16));
    }

    private static long Id(string identity)
    {
        ulong hash = 14695981039346656037;
        foreach (var c in identity)
            hash = unchecked((hash ^ c) * 1099511628211);
        return unchecked((long)hash);
    }
}
