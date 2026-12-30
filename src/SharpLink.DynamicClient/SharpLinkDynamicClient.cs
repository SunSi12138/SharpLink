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
        _channel = SchemaChannelProjection.Create(client, entry, schema, out var descriptors);
        var methods = new Method[descriptors.Length];
        for (var i = 0; i < methods.Length; i++)
        {
            var method = schema.Methods[i];
            methods[i] = new(method, descriptors[i].Invocation,
                new ValueCodec(schema, method.ResponseTypeIndex, method.ResponseNullable));
        }
        _methods = methods.ToFrozenDictionary(static method => method.Schema.Name, StringComparer.Ordinal);
    }

    /// <summary>Resolves a fully qualified or unambiguous short contract name using authorized discovery.</summary>
    public static async ValueTask<SharpLinkDynamicClient> CreateAsync(ISharpLinkClient client, string contractName,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentException.ThrowIfNullOrWhiteSpace(contractName);
        var entries = await client.ListSchemasAsync(cancellationToken).ConfigureAwait(false);
        // A name without a qualifier can identify both a global contract and a namespaced one.
        var suffix = contractName.Contains('.') ? null : "." + contractName;
        var matches = entries.Where(entry => entry.ContractName == contractName ||
            suffix is not null && entry.ContractName.EndsWith(suffix, StringComparison.Ordinal)).Take(2).ToArray();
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
