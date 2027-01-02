namespace SharpLink.Interop.JsonRpc;

// Both Utf8JsonWriter and generated codecs may request more contiguous space than they advance.
internal sealed class BoundedWriter(int limit) : IRpcByteBufferWriter
{
    private byte[] _bytes = [];
    public int WrittenCount { get; private set; }
    public ReadOnlyMemory<byte> WrittenMemory => _bytes.AsMemory(0, WrittenCount);
    public Span<byte> WrittenSpan => _bytes.AsSpan(0, WrittenCount);
    public int Capacity => _bytes.Length;
    public void Clear() => WrittenCount = 0;
    public void Dispose() { }

    public void Advance(int count)
    {
        if ((uint)count > (uint)Math.Min(Capacity - WrittenCount, limit - WrittenCount))
            throw JsonRpcWire.Limit();
        WrittenCount += count;
    }

    public Memory<byte> GetMemory(int sizeHint = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(sizeHint);
        if (sizeHint > Math.Max(limit * 2, 4096))
            throw JsonRpcWire.Limit();
        var required = WrittenCount + Math.Max(1, sizeHint);
        if (required > Capacity)
            Array.Resize(ref _bytes, Math.Max(required, Math.Min(limit, Math.Max(256, Capacity * 2))));
        return _bytes.AsMemory(WrittenCount);
    }

    public Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;
}

internal static class JsonRpcWire
{
    // Keep terminal errors deliverable even when the configured payload limit is very small.
    internal const int ErrorCapacity = 16 * 1024;

    internal static SharpLinkException Limit() => new(SharpLinkErrorCode.ResourceExhausted, "JSON-RPC limit exceeded.");

    internal static SharpLinkException Invalid() => new(SharpLinkErrorCode.InvalidArgument, "Invalid parameters.");

    internal static string? IdKey(JsonElement id) => id.ValueKind switch
    {
        JsonValueKind.Null => "null",
        JsonValueKind.String when id.GetString() is { Length: <= 256 } value &&
            !value.StartsWith("s:", StringComparison.Ordinal) => "str:" + value,
        JsonValueKind.Number when id.GetRawText() is { Length: <= 128 } number => "num:" + number,
        _ => null
    };

    internal static bool Unique(JsonElement value)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
            if (!names.Add(property.Name)) return false;
        return true;
    }

    internal static byte[] Message(int limit, JsonElement id, Action<Utf8JsonWriter> write)
    {
        using var buffer = new BoundedWriter(limit);
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartObject();
        writer.WriteString("jsonrpc", "2.0");
        if (id.ValueKind != JsonValueKind.Undefined)
        {
            writer.WritePropertyName("id");
            id.WriteTo(writer);
        }
        write(writer);
        writer.WriteEndObject();
        writer.Flush();
        return buffer.WrittenSpan.ToArray();
    }

    internal static void WriteError(Utf8JsonWriter writer, SharpLinkException failure, int? jsonCode = null)
    {
        writer.WriteStartObject("error");
        writer.WriteNumber("code", jsonCode ?? JsonRpcErrorCodeMapper.ToJsonRpcCode(failure.Code));
        writer.WriteString("message", failure.Message);
        writer.WriteStartObject("data");
        writer.WriteString("code", failure.Code.ToString());
        writer.WriteNumber("detailCode", failure.DetailCode);
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    internal static byte[] Error(JsonElement id, SharpLinkException failure, int? jsonCode = null)
        => Message(ErrorCapacity, id, writer =>
        {
            if (id.ValueKind == JsonValueKind.Undefined) writer.WriteNull("id");
            WriteError(writer, failure, jsonCode);
        });

    internal static byte[] InvalidRequest(bool parse = false)
        => Error(default, new SharpLinkException(SharpLinkErrorCode.ProtocolViolation,
            parse ? "Parse error." : "Invalid request."), parse ? -32700 : -32600);

    internal static SharpLinkException Failure(Exception exception, bool detailed)
    {
        var code = exception switch
        {
            SharpLinkException sharp => sharp.Code,
            OperationCanceledException => SharpLinkErrorCode.Cancelled,
            _ => SharpLinkErrorCode.Internal
        };
        string? message = null;
        if (detailed)
        {
            // Message is virtual. Bound the value we actually send and keep
            // the original failure if application code cannot describe it.
            try { message = exception.Message; }
            catch (Exception) { }
        }
        return new SharpLinkException(code, (exception as SharpLinkException)?.DetailCode ?? 0,
            message is { Length: <= 1024 } ? message : code.ToString());
    }
}
