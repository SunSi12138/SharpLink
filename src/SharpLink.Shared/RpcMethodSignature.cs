using System.Collections.Generic;
using System.Globalization;

namespace SharpLink;

// Compiled independently by the generator and the offline contract reader.
// Neither side needs to load the other's assembly to reproduce a signature.
internal static class RpcMethodSignature
{
    internal static List<string> Begin(long methodId, string kind, bool cancellable, bool idempotent,
        bool hasTimeout, long? timeoutTicks, int count) =>
    [
        "method/v2",
        methodId.ToString(CultureInfo.InvariantCulture),
        kind,
        cancellable ? "cancellable" : "non-cancellable",
        idempotent ? "idempotent" : "non-idempotent",
        hasTimeout ? "timeout" : "no-timeout",
        timeoutTicks?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
        count.ToString(CultureInfo.InvariantCulture)
    ];

    internal static void AddParameter(List<string> parts, int index, string name, bool stream, bool nullable, string codec)
    {
        // The schema name, before language-specific escaping, is the binding
        // key. Reordering equal-typed slots invalidates plans but not MethodId.
        parts.Add(index.ToString(CultureInfo.InvariantCulture));
        parts.Add(name);
        parts.Add(stream ? "stream" : "unary");
        parts.Add(nullable ? "nullable" : "non-nullable");
        parts.Add(codec);
    }

    internal static void AddResponse(List<string> parts, bool stream, bool nullable, string codec)
    {
        parts.Add(stream ? "response:stream" : "response:unary");
        parts.Add(nullable ? "nullable" : "non-nullable");
        parts.Add(codec);
    }
}
