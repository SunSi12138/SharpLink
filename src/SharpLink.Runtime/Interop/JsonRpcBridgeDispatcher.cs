using System.Buffers;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;

namespace SharpLink.Runtime;

/// <summary>
/// NativeAOT-safe JSON-RPC 2.0 boundary bridge dispatcher (RFC-004):
/// bridges external JSON-RPC 2.0 calls (HTTP / WebSocket / stdio) to binary SharpPack handlers via
/// pure-data <see cref="SharpLinkContractSchema"/> without reflection or impact on native C# binary hot paths.
/// Supports Unary, OneWay notifications, bounded Batches, <c>$/cancelRequest</c>, opt-in schema introspection,
/// structured <see cref="SharpLinkErrorCode"/> mapping, and domain-separated reverse Peer callback IDs.
/// </summary>
internal sealed class JsonRpcBridgeDispatcher
{
    private readonly JsonRpcBridgeOptions _options;
    private readonly ConcurrentDictionary<string, SharpLinkContractSchema> _schemas = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, RegisteredMethod> _methods = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _inFlight = new(StringComparer.Ordinal);
    private long _reverseRequestSequence;

    private sealed record RegisteredMethod(
        SharpLinkContractSchema Schema,
        SchemaMethodDescriptor Method,
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask<ReadOnlyMemory<byte>>> Handler);

    public JsonRpcBridgeDispatcher(JsonRpcBridgeOptions? options = null)
    {
        _options = options ?? new JsonRpcBridgeOptions();
    }

    /// <summary>Allocates a domain-separated JSON-RPC request ID (<c>"s:&lt;seq&gt;"</c>) for reverse Peer callbacks.</summary>
    public string AllocateServerCallbackId()
        => $"s:{Interlocked.Increment(ref _reverseRequestSequence)}";

    /// <summary>Registers a validated contract schema and its binary method handlers for JSON-RPC bridging.</summary>
    public void RegisterContract(
        SharpLinkContractSchema schema,
        IReadOnlyDictionary<string, Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask<ReadOnlyMemory<byte>>>> handlers,
        SharpLinkSchemaValidationOptions? validationOptions = null)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(handlers);
        SharpLinkSchemaValidator.Validate(schema, validationOptions);

        _schemas[schema.ContractName] = schema;
        foreach (var method in schema.Methods)
        {
            if (handlers.TryGetValue(method.Name, out var handler))
            {
                var fullMethod = $"{schema.ContractName}.{method.Name}";
                _methods[fullMethod] = new RegisteredMethod(schema, method, handler);
            }
        }
    }

    /// <summary>
    /// Processes one UTF-8 JSON-RPC 2.0 payload (single request, notification, or batch).
    /// Returns <see langword="null"/> when all items were notifications requiring no reply.
    /// </summary>
    public async ValueTask<byte[]?> HandleMessageAsync(
        ReadOnlyMemory<byte> utf8Request,
        CancellationToken transportCancellation = default)
    {
        if (utf8Request.Length == 0 || utf8Request.Length > _options.MaxJsonPayloadBytes)
        {
            return WriteStandaloneError(
                null,
                utf8Request.Length == 0 ? -32700 : JsonRpcErrorCodeMapper.ToJsonRpcCode(SharpLinkErrorCode.ResourceExhausted),
                utf8Request.Length == 0 ? SharpLinkErrorCode.ProtocolViolation : SharpLinkErrorCode.ResourceExhausted,
                utf8Request.Length == 0 ? "Empty JSON-RPC payload." : "JSON-RPC payload exceeds MaxJsonPayloadBytes.");
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(utf8Request, new JsonDocumentOptions { MaxDepth = _options.MaxJsonDepth });
        }
        catch (JsonException)
        {
            return WriteStandaloneError(null, -32700, SharpLinkErrorCode.ProtocolViolation, "Invalid JSON payload.");
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Array)
            {
                var len = root.GetArrayLength();
                if (len == 0)
                    return WriteStandaloneError(null, -32600, SharpLinkErrorCode.ProtocolViolation, "Empty batch.");
                if (len > _options.MaxBatchSize)
                    return WriteStandaloneError(null, JsonRpcErrorCodeMapper.ToJsonRpcCode(SharpLinkErrorCode.ResourceExhausted),
                        SharpLinkErrorCode.ResourceExhausted, $"Batch size {len} exceeds MaxBatchSize ({_options.MaxBatchSize}).");

                var responses = new List<byte[]>(len);
                for (var i = 0; i < len; i++)
                {
                    var itemResp = await HandleSingleAsync(root[i], transportCancellation).ConfigureAwait(false);
                    if (itemResp is not null)
                        responses.Add(itemResp);
                }

                if (responses.Count == 0)
                    return null;

                var batchOut = new ArrayBufferWriter<byte>();
                batchOut.GetSpan(1)[0] = (byte)'[';
                batchOut.Advance(1);
                for (var i = 0; i < responses.Count; i++)
                {
                    if (i > 0)
                    {
                        batchOut.GetSpan(1)[0] = (byte)',';
                        batchOut.Advance(1);
                    }
                    responses[i].CopyTo(batchOut.GetSpan(responses[i].Length));
                    batchOut.Advance(responses[i].Length);
                }
                batchOut.GetSpan(1)[0] = (byte)']';
                batchOut.Advance(1);
                return batchOut.WrittenSpan.ToArray();
            }

            return await HandleSingleAsync(root, transportCancellation).ConfigureAwait(false);
        }
    }

    private async ValueTask<byte[]?> HandleSingleAsync(JsonElement elem, CancellationToken transportCancellation)
    {
        if (elem.ValueKind != JsonValueKind.Object)
            return WriteStandaloneError(null, -32600, SharpLinkErrorCode.ProtocolViolation, "JSON-RPC request must be an object.");

        if (!elem.TryGetProperty("jsonrpc", out var ver) || !ver.ValueEquals("2.0"))
            return WriteStandaloneError(null, -32600, SharpLinkErrorCode.ProtocolViolation, "Missing or unsupported jsonrpc version.");

        var hasId = elem.TryGetProperty("id", out var idElem);
        var idKey = hasId ? NormalizeIdKey(idElem) : null;

        if (!elem.TryGetProperty("method", out var methodElem) || methodElem.ValueKind != JsonValueKind.String)
            return hasId ? WriteStandaloneError(idElem, -32600, SharpLinkErrorCode.ProtocolViolation, "Missing method name.") : null;

        var methodName = methodElem.GetString()!;
        var hasParams = elem.TryGetProperty("params", out var paramsElem);

        // Built-in $/cancelRequest notification (RFC-004 §3.3).
        if (methodName == "$/cancelRequest")
        {
            if (hasParams && paramsElem.ValueKind == JsonValueKind.Object && paramsElem.TryGetProperty("id", out var cancelId))
            {
                if (_inFlight.TryGetValue(NormalizeIdKey(cancelId), out var targetCts))
                    targetCts.Cancel();
            }
            return null;
        }

        // Built-in opt-in pure-data schema introspection (RFC-003 / RFC-004).
        if (methodName is "sharplink.schema.list" or "sharplink.schema.get")
        {
            if (!_options.EnableSchemaIntrospection)
            {
                return hasId
                    ? WriteStandaloneError(idElem, -32601, SharpLinkErrorCode.Unimplemented, "Schema introspection is disabled.")
                    : null;
            }
            return hasId ? HandleSchemaIntrospection(idElem, methodName, hasParams ? paramsElem : default) : null;
        }

        if (!_methods.TryGetValue(methodName, out var registered))
        {
            return hasId
                ? WriteStandaloneError(idElem, -32601, SharpLinkErrorCode.Unimplemented, $"Method '{methodName}' not found.")
                : null;
        }

        using var callCts = CancellationTokenSource.CreateLinkedTokenSource(transportCancellation);
        if (idKey is not null)
            _inFlight[idKey] = callCts;

        try
        {
            ReadOnlyMemory<byte> binaryRequest = ReadOnlyMemory<byte>.Empty;
            if (registered.Method.RequestTypeIndex >= 0)
            {
                if (!hasParams)
                    throw new SharpLinkException(SharpLinkErrorCode.InvalidArgument, "Missing required params.");

                var rawParamsUtf8 = Encoding.UTF8.GetBytes(paramsElem.GetRawText());
                var binWriter = new ArrayBufferWriter<byte>();
                StreamingJsonSharpPackTranscoder.TranscodeJsonToBinary(
                    rawParamsUtf8,
                    registered.Schema,
                    registered.Method.RequestTypeIndex,
                    binWriter,
                    _options.MaxJsonDepth);
                binaryRequest = binWriter.WrittenMemory.ToArray();
            }

            var binaryResponse = await registered.Handler(binaryRequest, callCts.Token).ConfigureAwait(false);
            if (!hasId || registered.Method.IsOneWay)
                return null;

            return WriteSuccessResponse(idElem, registered.Schema, registered.Method.ResponseTypeIndex, binaryResponse.Span);
        }
        catch (OperationCanceledException) when (callCts.IsCancellationRequested)
        {
            return hasId
                ? WriteStandaloneError(idElem, JsonRpcErrorCodeMapper.ToJsonRpcCode(SharpLinkErrorCode.Cancelled), SharpLinkErrorCode.Cancelled, "Request was canceled.")
                : null;
        }
        catch (SharpLinkException error)
        {
            return hasId
                ? WriteStandaloneError(idElem, JsonRpcErrorCodeMapper.ToJsonRpcCode(error.Code), error.Code, error.Message)
                : null;
        }
        catch (Exception error)
        {
            var msg = _options.EnableDetailedErrors ? error.Message : "Internal server error.";
            return hasId
                ? WriteStandaloneError(idElem, -32603, SharpLinkErrorCode.Internal, msg)
                : null;
        }
        finally
        {
            if (idKey is not null)
                _inFlight.TryRemove(idKey, out _);
        }
    }

    private byte[] HandleSchemaIntrospection(JsonElement idElem, string methodName, JsonElement paramsElem)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartObject();
        writer.WriteString("jsonrpc", "2.0");
        writer.WritePropertyName("id");
        idElem.WriteTo(writer);

        if (methodName == "sharplink.schema.list")
        {
            writer.WriteStartArray("result");
            foreach (var name in _schemas.Keys.OrderBy(static k => k, StringComparer.Ordinal))
                writer.WriteStringValue(name);
            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.Flush();
            return buffer.WrittenSpan.ToArray();
        }

        string? requested = null;
        if (paramsElem.ValueKind == JsonValueKind.Object &&
            paramsElem.TryGetProperty("contract", out var cProp) &&
            cProp.ValueKind == JsonValueKind.String)
        {
            requested = cProp.GetString();
        }

        if (requested is null || !_schemas.TryGetValue(requested, out var schema))
            return WriteStandaloneError(idElem, -32601, SharpLinkErrorCode.NotFound, "Requested contract schema was not found.");

        writer.WriteStartObject("result");
        writer.WriteString("contractName", schema.ContractName);
        writer.WriteString("version", schema.Version);
        writer.WriteNumber("contractId", schema.ContractId);
        writer.WriteStartArray("methods");
        foreach (var m in schema.Methods)
        {
            writer.WriteStartObject();
            writer.WriteString("name", m.Name);
            writer.WriteNumber("methodId", m.MethodId);
            writer.WriteBoolean("isOneWay", m.IsOneWay);
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.Flush();
        return buffer.WrittenSpan.ToArray();
    }

    private static byte[] WriteSuccessResponse(
        JsonElement idElem,
        SharpLinkContractSchema schema,
        int responseTypeIndex,
        ReadOnlySpan<byte> binaryResponse)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartObject();
        writer.WriteString("jsonrpc", "2.0");
        writer.WritePropertyName("id");
        idElem.WriteTo(writer);
        writer.WritePropertyName("result");
        if (responseTypeIndex < 0)
            writer.WriteNullValue();
        else
            StreamingJsonSharpPackTranscoder.TranscodeBinaryToJson(binaryResponse, schema, responseTypeIndex, writer);
        writer.WriteEndObject();
        writer.Flush();
        return buffer.WrittenSpan.ToArray();
    }

    private static byte[] WriteStandaloneError(
        JsonElement? idElem,
        int jsonRpcCode,
        SharpLinkErrorCode sharpLinkCode,
        string message)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartObject();
        writer.WriteString("jsonrpc", "2.0");
        writer.WritePropertyName("id");
        if (idElem.HasValue)
            idElem.Value.WriteTo(writer);
        else
            writer.WriteNullValue();
        writer.WriteStartObject("error");
        writer.WriteNumber("code", jsonRpcCode);
        writer.WriteString("message", message);
        writer.WriteStartObject("data");
        writer.WriteString("code", sharpLinkCode.ToString());
        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.Flush();
        return buffer.WrittenSpan.ToArray();
    }

    private static string NormalizeIdKey(JsonElement idElem)
        => $"{(byte)idElem.ValueKind}:{idElem.GetRawText()}";
}
