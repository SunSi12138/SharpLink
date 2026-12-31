using System.Text.Json;
using System.Text.Json.Nodes;

namespace SharpLink;

// The Node does not reference the optional Schema package. Reduce the generated
// document before it leaves the publisher, including types used only by hidden
// methods. Remap in original index order so the bytes are deterministic.
internal static class SchemaVisibility
{
    internal static byte[] Project(ReadOnlySpan<byte> source, IReadOnlySet<long> permitted)
    {
        var root = JsonNode.Parse(source)!.AsObject();
        var methods = root["methods"]!.AsArray();
        var types = root["types"]!.AsArray();
        var reachable = new bool[types.Count];
        var pending = new Stack<int>();
        for (int i = methods.Count - 1; i >= 0; --i)
        {
            var method = methods[i]!;
            if (!permitted.Contains(method["methodId"]!.GetValue<long>())) methods.RemoveAt(i);
            else Visit(method, Mark);
        }
        if (methods.Count != permitted.Count)
            throw new SharpLinkException(SharpLinkErrorCode.FailedPrecondition, "Published method set differs from schema.");
        while (pending.TryPop(out var next)) Visit(types[next]!, Mark);

        var indices = new int[types.Count];
        int count = 0;
        for (var i = 0; i < types.Count; i++)
            if (reachable[i]) indices[i] = count++;
        for (var i = types.Count - 1; i >= 0; i--)
            if (reachable[i]) Visit(types[i]!, Remap);
            else types.RemoveAt(i);
        foreach (var method in methods) Visit(method!, Remap);
        if (root["enums"] is JsonArray enums)
        {
            for (int i = enums.Count - 1; i >= 0; i--)
            {
                var entry = enums[i]!;
                if (reachable[entry["typeIndex"]!.GetValue<int>()]) Remap(entry, "typeIndex");
                else enums.RemoveAt(i);
            }
        }
        var result = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(result)) root.WriteTo(writer);
        return result.WrittenSpan.ToArray();

        void Mark(JsonNode node, string name)
        {
            int index = node[name]!.GetValue<int>();
            if (index < 0 || reachable[index]) return;
            reachable[index] = true;
            pending.Push(index);
        }

        void Remap(JsonNode node, string name)
        {
            int index = node[name]!.GetValue<int>();
            if (index >= 0) node[name] = indices[index];
        }
    }

    private static void Visit(JsonNode node, Action<JsonNode, string> visit)
    {
        if (node["requestTypeIndex"] != null) visit(node, "requestTypeIndex");
        if (node["responseTypeIndex"] != null) visit(node, "responseTypeIndex");
        if (node["keyTypeIndex"] != null) visit(node, "keyTypeIndex");
        if (node["elementTypeIndex"] != null) visit(node, "elementTypeIndex");
        if (node["fields"] is JsonArray fields)
            foreach (var field in fields) visit(field!, "typeIndex");
        if (node["streams"] is JsonArray streams)
            foreach (var stream in streams) visit(stream!, "typeIndex");
    }
}
