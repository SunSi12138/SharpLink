using System.Text.Json;

namespace SharpLink.Server;

internal sealed partial class ServiceRegistration
{
    // Native codec IDs deliberately erase optional reference annotations. An older
    // Schema reader, however, rejects null even in an optional field when present.
    // Read only the two local manifests, before publication and outside the registry lock.
    internal bool PreservesSchemaOf(ServiceRegistration primary)
    {
        if (ReferenceEquals(_schemaSource, primary._schemaSource) && ContractType == primary.ContractType)
            return true;

        if (!primary.TryReadGeneratedSchema(false, ContractBindingWire.MaxSchemaBytes, out var original) ||
            !TryReadGeneratedSchema(false, ContractBindingWire.MaxSchemaBytes, out var candidate))
            return false;

        var sameOwner = RegisteredContractFingerprint == primary.RegisteredContractFingerprint;
        if (original.IsEmpty)
            return candidate.IsEmpty || !sameOwner;
        if (candidate.IsEmpty)
            return false;
        if (original.SequenceEqual(candidate))
            return true;

        return CanarySchema.Preserves(primary._contractDescriptor, _contractDescriptor,
            original, candidate, requireSymmetry: sameOwner);
    }
}

internal static class CanarySchema
{
    internal static bool Preserves(SharpLinkGeneratedContractDescriptor primary, SharpLinkGeneratedContractDescriptor replacement,
        ReadOnlySpan<byte> original, ReadOnlySpan<byte> candidate, bool requireSymmetry)
    {
        // The server needs only the nullability edges of generated documents.
        // Parsing and all graph state are scoped to this one staging attempt.
        var options = new JsonDocumentOptions { MaxDepth = 8, AllowDuplicateProperties = false };
        using var left = JsonDocument.Parse(original.ToArray(), options);
        using var right = JsonDocument.Parse(candidate.ToArray(), options);
        var before = left.RootElement;
        var after = right.RootElement;
        if (before.GetProperty("contractId").GetInt64() != primary.ContractId ||
            after.GetProperty("contractId").GetInt64() != replacement.ContractId)
            return false;

        var required = before.GetProperty("methods").EnumerateArray()
            .ToDictionary(static method => method.GetProperty("methodId").GetInt64());
        var offered = after.GetProperty("methods").EnumerateArray()
            .ToDictionary(static method => method.GetProperty("methodId").GetInt64());
        var comparison = new CanarySchemaComparison(before.GetProperty("types").EnumerateArray().ToArray(),
            after.GetProperty("types").EnumerateArray().ToArray(), requireSymmetry);
        foreach (var method in primary.Methods)
        {
            if (!required.TryGetValue(method.MethodId, out var from) ||
                !offered.TryGetValue(method.MethodId, out var to) ||
                from.GetProperty("signatureHash").GetUInt64() != method.SignatureHash ||
                !replacement.Methods.Any(m => m.MethodId == method.MethodId &&
                    m.SignatureHash == to.GetProperty("signatureHash").GetUInt64()) ||
                !comparison.Accepts(from, to))
                return false;
        }
        return true;
    }

    private sealed class CanarySchemaComparison(JsonElement[] original, JsonElement[] candidate, bool requireSymmetry)
    {
        // A shared DTO can be an input and a result, with opposite compatibility rules.
        private readonly Dictionary<(int Old, int New, bool Input), bool> _checked = [];

        internal bool Accepts(JsonElement from, JsonElement to)
            => MatchesIndex(from, to, "requestTypeIndex", input: true, depth: 1)
               && MatchesFields(from, to, "streams", input: true, depth: 1)
               && AcceptsNulls(from, to, "responseNullable", input: false)
               && MatchesIndex(from, to, "responseTypeIndex", input: false, depth: 1);

        private bool AcceptsNulls(JsonElement from, JsonElement to, string property, bool input)
        {
            var oldNullable = from.TryGetProperty(property, out var a) && a.GetBoolean();
            var newNullable = to.TryGetProperty(property, out var b) && b.GetBoolean();
            // A binder that can resolve either projection to the same generation
            // needs both directions. Node bindings always check the method view.
            return oldNullable == newNullable || (!requireSymmetry && newNullable == input);
        }

        private bool MatchesFields(JsonElement from, JsonElement to, string property, bool input, int depth)
        {
            if (!from.TryGetProperty(property, out var previous))
                return !to.TryGetProperty(property, out _);
            if (!to.TryGetProperty(property, out var current) || previous.GetArrayLength() != current.GetArrayLength())
                return false;
            // Generated fields are in wire order (ascending tag for tagged DTOs).
            var fields = current.EnumerateArray();
            foreach (var field in previous.EnumerateArray())
            {
                if (!fields.MoveNext() || Tag(field) != Tag(fields.Current) ||
                    !AcceptsNulls(field, fields.Current, "isNullable", input) ||
                    !MatchesIndex(field, fields.Current, "typeIndex", input, depth))
                    return false;
            }
            return true;

            static uint Tag(JsonElement field) => field.TryGetProperty("fieldId", out var id) ? id.GetUInt32() : 0;
        }

        private bool MatchesIndex(JsonElement from, JsonElement to, string property, bool input, int depth)
        {
            // Added methods can renumber every type. Follow corresponding edges
            // independently instead of equating table indices or CLR type names.
            if (!from.TryGetProperty(property, out var left))
                return !to.TryGetProperty(property, out _);
            if (!to.TryGetProperty(property, out var right))
                return false;
            var a = left.GetInt32();
            var b = right.GetInt32();
            if (a == -1 || b == -1)
                return a == b;
            if (depth > 32 || (uint)a >= (uint)original.Length || (uint)b >= (uint)candidate.Length)
                return false;
            var pair = (a, b, input);
            // A back edge observes false. Only a completely checked DAG node is reusable.
            if (!_checked.TryAdd(pair, false))
                return _checked[pair];

            var oldNode = original[a];
            var newNode = candidate[b];
            return _checked[pair] =
                oldNode.GetProperty("kind").GetInt32() == newNode.GetProperty("kind").GetInt32()
                && AcceptsNulls(oldNode, newNode, "elementNullable", input)
                && MatchesIndex(oldNode, newNode, "elementTypeIndex", input, depth + 1)
                && MatchesIndex(oldNode, newNode, "keyTypeIndex", input, depth + 1)
                && MatchesFields(oldNode, newNode, "fields", input, depth + 1);
        }
    }
}
