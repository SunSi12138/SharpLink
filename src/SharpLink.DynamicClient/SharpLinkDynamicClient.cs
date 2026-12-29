using System.Buffers;
using System.Collections.Frozen;
using System.Text.Json;
using SharpLink.Abstractions;
using SharpLink.Abstractions.Generated;
using SharpLink.Client;
using SharpLink.Schema;
using SharpLink.Sdk;

namespace SharpLink.DynamicClient;

/// <summary>Builds native clients that have no local generated contract registrations.</summary>
public static class DynamicClientBuilderExtensions
{
    /// <summary>Builds a client using an empty generated manifest catalog. Connect it before discovering services.</summary>
    public static ISharpLinkClient BuildSchemaOnlyClient(this SharpLinkClientBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.BuildSchemaOnly();
    }
}

/// <summary>
/// A schema-driven view of a single remote contract. The caller retains ownership of the connected client.
/// Arguments are UTF-8 JSON objects keyed by parameter name, or arrays in declaration order.
/// Only binary RPC payloads are sent to the service.
/// </summary>
public sealed partial class SharpLinkDynamicClient
{
    private readonly IRpcContractChannel _channel;
    private readonly FrozenDictionary<string, Method> _methods;

    /// <summary>Gets the validated contract and its immutable type and method tables.</summary>
    public SharpLinkContractSchema Schema { get; }

    private SharpLinkDynamicClient(SharpLinkClient client, SharpLinkSchemaEntry entry, SharpLinkContractSchema schema)
    {
        Schema = schema;
        var descriptors = new SharpLinkGeneratedMethodDescriptor[schema.Methods.Count];
        var methods = new Method[descriptors.Length];
        for (var i = 0; i < methods.Length; i++)
        {
            var method = schema.Methods[i];
            var invocation = Describe(schema, method);
            descriptors[i] = new(method.Name, TypeName(method.RequestTypeIndex), TypeName(method.ResponseTypeIndex),
                method.SignatureHash.ToString("x16", System.Globalization.CultureInfo.InvariantCulture), invocation)
            { SignatureHash = method.SignatureHash };
            methods[i] = new(method, invocation, new ValueCodec(schema, method.ResponseTypeIndex, method.ResponseNullable));
        }
        _methods = methods.ToFrozenDictionary(static method => method.Schema.Name, StringComparer.Ordinal);
        _channel = client.CreateSchemaChannel(entry.ContractName, entry.ContractId, entry.AssemblyHash, descriptors);

        string TypeName(int index) => index < 0 ? "" : schema.Types[index].Name;
    }

    /// <summary>Resolves a fully qualified or unambiguous short contract name using authorized discovery.</summary>
    public static async ValueTask<SharpLinkDynamicClient> CreateAsync(ISharpLinkClient client, string contractName,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentException.ThrowIfNullOrWhiteSpace(contractName);
        var entries = await client.ListSchemasAsync(cancellationToken).ConfigureAwait(false);
        var matches = entries.Where(entry => entry.ContractName == contractName).Take(2).ToArray();
        if (matches.Length == 0 && !contractName.Contains('.'))
            matches = entries.Where(entry => entry.ContractName.EndsWith("." + contractName, StringComparison.Ordinal))
                .Take(2).ToArray();
        if (matches.Length == 0)
            throw new SharpLinkException(SharpLinkErrorCode.NotFound, "No visible contract matches this name.");
        if (matches.Length != 1)
            throw Invalid("Ambiguous contract name. Specify its fully qualified name or contract ID.");

        var entry = matches[0];
        var document = await client.GetSchemaAsync(entry.ContractId, cancellationToken).ConfigureAwait(false);
        if (entry.ContractId != document.Entry.ContractId || entry.ContractName != document.Entry.ContractName ||
            entry.AssemblyHash != document.Entry.AssemblyHash)
            throw Mismatch("The contract changed between discovery and acquisition.");
        return Create(client, document);
    }

    /// <summary>Acquires a contract by its exact ID without listing the catalog.</summary>
    public static async ValueTask<SharpLinkDynamicClient> CreateAsync(ISharpLinkClient client, long contractId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        var document = await client.GetSchemaAsync(contractId, cancellationToken).ConfigureAwait(false);
        if (document.Entry.ContractId != contractId)
            throw Mismatch("Discovery returned a different contract ID.");
        return Create(client, document);
    }

    /// <summary>Uses a previously acquired discovery document. Every new session must advertise the same owner hash.</summary>
    public static SharpLinkDynamicClient Create(ISharpLinkClient client, SharpLinkSchemaDocument document)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(document);
        if (client is not SharpLinkClient native)
            throw new NotSupportedException("Dynamic invocation requires a native SharpLink client.");
        var schema = SharpLinkSchemaCodec.Decode(document.Utf8Json.Span);
        var entry = document.Entry;
        ArgumentNullException.ThrowIfNull(entry);
        var name = schema.Namespace.Length == 0 ? schema.ContractName : schema.Namespace + "." + schema.ContractName;
        if (entry.ContractId != schema.ContractId || entry.ContractName != name || entry.AssemblyHash.IsEmpty)
            throw Mismatch("The schema identity does not match its discovery entry.");
        return new SharpLinkDynamicClient(native, entry, schema);
    }

    /// <summary>Prepares the native contract binding eagerly. The first call otherwise binds on demand.</summary>
    public ValueTask PrepareAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
        => _channel.PrepareAsync(timeout, cancellationToken);

    /// <summary>Invokes a unary or one-way method. Acknowledgements and notifications return the JSON literal null.</summary>
    public async ValueTask<byte[]> InvokeAsync(string methodName, ReadOnlyMemory<byte> utf8Arguments = default,
        SharpLinkMetadata? metadata = null, CancellationToken cancellationToken = default)
    {
        var method = Resolve(methodName, false, false, cancellationToken);
        var request = Request(method, utf8Arguments);
        if (method.Invocation.Kind == RpcMethodKind.OneWay)
        {
            await _channel.InvokeOneWayAsync(method.Invocation, request, RequestCodec.Instance,
                default(RpcNoClientStreams), metadata, cancellationToken).ConfigureAwait(false);
            return "null"u8.ToArray();
        }
        if (!method.Invocation.HasResponsePayload)
        {
            await _channel.InvokeUnaryAsync(method.Invocation, request, RequestCodec.Instance,
                AckCodec.Instance, metadata, cancellationToken).ConfigureAwait(false);
            return "null"u8.ToArray();
        }
        return await _channel.InvokeUnaryAsync(method.Invocation, request, RequestCodec.Instance,
            method.Response, metadata, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Invokes a server stream and yields one owned UTF-8 JSON buffer per item.</summary>
    public IAsyncEnumerable<byte[]> InvokeServerStreamingAsync(string methodName,
        ReadOnlyMemory<byte> utf8Arguments = default, SharpLinkMetadata? metadata = null,
        CancellationToken cancellationToken = default)
    {
        var method = Resolve(methodName, false, true, cancellationToken);
        return _channel.InvokeServerStreamingAsync(method.Invocation, Request(method, utf8Arguments),
            RequestCodec.Instance, method.Response, metadata, cancellationToken);
    }

    private static RpcMethodDescriptor Describe(SharpLinkContractSchema schema, SchemaMethodDescriptor method)
    {
        if (method.RequestTypeIndex >= 0 && schema.Types[method.RequestTypeIndex].Kind != SchemaTypeKind.Arguments)
            throw Mismatch($"Method '{method.Name}' is missing its RPC argument vector.");
        var count = method.Streams?.Count ?? 0;
        if (count > ushort.MaxValue) throw Invalid("Too many input streams.");
        var output = method.Kind is SchemaMethodKind.ServerStream or SchemaMethodKind.Duplex ||
            method.Kind == SchemaMethodKind.NamedStream && method.HasStreamResponse;
        if (output && method.ResponseTypeIndex < 0)
            throw Mismatch("An output stream must declare an item type.");
        var kind = method.IsOneWay ? RpcMethodKind.OneWay
            : output ? count == 0 ? RpcMethodKind.ServerStreaming : RpcMethodKind.DuplexStreaming
            : count == 0 ? RpcMethodKind.Unary : RpcMethodKind.ClientStreaming;
        return new RpcMethodDescriptor(schema.ContractId, method.MethodId, kind, method.ResponseTypeIndex >= 0,
            count != 0, method.HasTimeoutAttribute, method.TimeoutTicks is { } ticks ? TimeSpan.FromTicks(ticks) : null,
            method.IsIdempotent, count, method.ResponseNullable)
        {
            SupportsCancellation = method.HasCancellationToken || output || count != 0
        };
    }

    // Optional JIT clients share exactly the discovery, invocation shape and session owner checks above.
    internal (IRpcContractChannel Channel, RpcMethodDescriptor Invocation, SchemaMethodDescriptor Schema)
        ResolveUnary(string name, CancellationToken cancellationToken)
    {
        var method = Resolve(name, false, false, cancellationToken);
        return (_channel, method.Invocation, method.Schema);
    }

    internal static IRpcCodec<SharpLinkNoResponse> Acknowledgement => AckCodec.Instance;

    private Method Resolve(string name, bool input, bool output, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (!_methods.TryGetValue(name, out var method))
            throw new SharpLinkException(SharpLinkErrorCode.Unimplemented, $"No method named '{name}' in this contract.");
        var streamsOutput = method.Invocation.Kind is RpcMethodKind.ServerStreaming or RpcMethodKind.DuplexStreaming;
        if (method.Invocation.HasClientStreams != input || streamsOutput != output)
            throw Invalid($"The selected invocation shape does not match '{name}'.");
        return method;
    }

    private EncodedRequest Request(Method method, ReadOnlyMemory<byte> json)
    {
        if (method.Schema.RequestTypeIndex < 0)
        {
            if (!json.IsEmpty)
            {
                try
                {
                    var reader = new Utf8JsonReader(json.Span);
                    if (!reader.Read() || reader.TokenType is not (JsonTokenType.StartObject or JsonTokenType.StartArray) ||
                        !reader.Read() || reader.TokenType is not (JsonTokenType.EndObject or JsonTokenType.EndArray) || reader.Read())
                        throw Invalid("A method without business arguments accepts only {} or [].");
                }
                catch (JsonException e)
                {
                    throw new SharpLinkException(SharpLinkErrorCode.InvalidArgument, "Invalid argument JSON.", e);
                }
            }
            return default;
        }
        // Own the bytes before crossing a bind, retry or deferred stream boundary.
        var buffer = new ArrayBufferWriter<byte>();
        StreamingJsonSharpPackTranscoder.TranscodeJsonToBinary(json.Span, Schema, method.Schema.RequestTypeIndex, buffer);
        return new(buffer.WrittenMemory);
    }

    private sealed record Method(SchemaMethodDescriptor Schema, RpcMethodDescriptor Invocation, IRpcCodec<byte[]> Response);
    private static SharpLinkException Invalid(string message) => new(SharpLinkErrorCode.InvalidArgument, message);
    private static SharpLinkException Mismatch(string message) => new(SharpLinkErrorCode.FailedPrecondition, message);
}
