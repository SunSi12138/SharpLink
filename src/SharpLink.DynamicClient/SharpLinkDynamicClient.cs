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
    private readonly bool _matchesOwner;
    private readonly FrozenDictionary<string, Method> _methods;

    /// <summary>Gets the validated contract and its immutable type and method tables.</summary>
    public SharpLinkContractSchema Schema { get; }

    private SharpLinkDynamicClient(ISharpLinkSchemaPeer client, SharpLinkSchemaEntry entry, SharpLinkContractSchema schema)
    {
        Schema = schema;
        _matchesOwner = entry.AssemblyHash == schema.AssemblyHash;
        var descriptors = SchemaChannelProjection.Project(entry, schema);
        _channel = client.CreateSchemaChannel(entry, Array.AsReadOnly(descriptors));
        var methods = new Method[descriptors.Length];
        for (var i = 0; i < methods.Length; i++)
        {
            var method = schema.Methods[i];
            IRpcCodec<byte[]> response = new ValueCodec(schema, method.ResponseTypeIndex, method.ResponseNullable);
            if (descriptors[i].Invocation.Kind is RpcMethodKind.ServerStreaming or RpcMethodKind.DuplexStreaming)
                response = SchemaChannelProjection.StreamOutput(schema, method.ResponseTypeIndex, response);
            methods[i] = new(method, descriptors[i].Invocation, response,
                method.Streams?.Select(f => new ValueCodec(schema, f.TypeIndex, f.IsNullable)).ToArray() ?? []);
        }
        _methods = methods.ToFrozenDictionary(static method => method.Schema.Name, StringComparer.Ordinal);
    }

    private sealed class NativePeer(SharpLinkClient client) : ISharpLinkSchemaPeer
    {
        public ValueTask<IReadOnlyList<SharpLinkSchemaEntry>> ListSchemasAsync(CancellationToken cancellationToken)
            => client.ListSchemasAsync(cancellationToken);

        public ValueTask<SharpLinkSchemaDocument> GetSchemaAsync(long contractId, CancellationToken cancellationToken)
            => client.GetSchemaAsync(contractId, cancellationToken);

        public IRpcContractChannel CreateSchemaChannel(SharpLinkSchemaEntry entry,
            IReadOnlyList<SharpLinkGeneratedMethodDescriptor> methods)
            => client.CreateSchemaChannel(entry.ContractName, entry.ContractId, entry.AssemblyHash, methods);
    }

    private static NativePeer Native(ISharpLinkClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        return client is SharpLinkClient native ? new(native) :
            throw new NotSupportedException("Dynamic invocation requires a native SharpLink client.");
    }

    /// <summary>Discovers a contract by name on a native client.</summary>
    public static ValueTask<SharpLinkDynamicClient> CreateAsync(ISharpLinkClient client, string contractName,
        CancellationToken cancellationToken = default) => CreateAsync(Native(client), contractName, cancellationToken);

    /// <summary>Discovers a contract by exact ID on a native client.</summary>
    public static ValueTask<SharpLinkDynamicClient> CreateAsync(ISharpLinkClient client, long contractId,
        CancellationToken cancellationToken = default) => CreateAsync(Native(client), contractId, cancellationToken);

    /// <summary>Projects an acquired document onto a native client.</summary>
    public static SharpLinkDynamicClient Create(ISharpLinkClient client, SharpLinkSchemaDocument document)
        => Create(Native(client), document);

    /// <summary>Resolves a fully qualified or unique short name within an authorized catalog.</summary>
    public static SharpLinkSchemaEntry ResolveName(IReadOnlyList<SharpLinkSchemaEntry> entries, string contractName)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentException.ThrowIfNullOrWhiteSpace(contractName);
        // A name without a qualifier can identify both a global contract and a namespaced one.
        var suffix = contractName.Contains('.') ? null : "." + contractName;
        var matches = entries.Where(entry => entry.ContractName == contractName ||
            suffix is not null && entry.ContractName.EndsWith(suffix, StringComparison.Ordinal)).Take(2).ToArray();
        if (matches.Length == 0)
            throw new SharpLinkException(SharpLinkErrorCode.NotFound, "No visible contract matches this name.");
        if (matches.Length != 1)
            throw Invalid("Ambiguous contract name. Specify its fully qualified name or contract ID.");

        return matches[0];
    }

    /// <summary>Resolves a fully qualified or unambiguous short contract name using authorized discovery.</summary>
    public static async ValueTask<SharpLinkDynamicClient> CreateAsync(ISharpLinkSchemaPeer client, string contractName,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentException.ThrowIfNullOrWhiteSpace(contractName);
        var entries = await client.ListSchemasAsync(cancellationToken).ConfigureAwait(false);
        var entry = ResolveName(entries, contractName);
        var document = await client.GetSchemaAsync(entry.ContractId, cancellationToken).ConfigureAwait(false);
        if (entry != document.Entry)
            throw Mismatch("The contract changed between discovery and acquisition.");
        return Create(client, document);
    }

    /// <summary>Acquires a contract by its exact ID without listing the catalog.</summary>
    public static async ValueTask<SharpLinkDynamicClient> CreateAsync(ISharpLinkSchemaPeer client, long contractId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        var document = await client.GetSchemaAsync(contractId, cancellationToken).ConfigureAwait(false);
        if (document.Entry.ContractId != contractId)
            throw Mismatch("Discovery returned a different contract ID.");
        return Create(client, document);
    }

    /// <summary>Uses a previously acquired discovery document. Every new session must advertise the same owner hash.</summary>
    public static SharpLinkDynamicClient Create(ISharpLinkSchemaPeer client, SharpLinkSchemaDocument document)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(document);
        var schema = SharpLinkSchemaCodec.Decode(document.Utf8Json.Span);
        var entry = document.Entry;
        ArgumentNullException.ThrowIfNull(entry);
        return new SharpLinkDynamicClient(client, entry, schema);
    }

    /// <summary>Prepares the native contract binding eagerly. The first call otherwise binds on demand.</summary>
    public async ValueTask PrepareAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureOwner();
        SchemaChannelProjection.RequireBindings(Schema);
        await _channel.PrepareAsync(timeout, cancellationToken).ConfigureAwait(false);
    }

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
        return new SingleReader<byte[]>(_channel.InvokeServerStreamingAsync(method.Invocation, Request(method, utf8Arguments),
            RequestCodec.Instance, method.Response, metadata, cancellationToken));
    }

    // Optional JIT clients share exactly the discovery, invocation shape and session owner checks above.
    internal (IRpcContractChannel Channel, RpcMethodDescriptor Invocation, SchemaMethodDescriptor Schema)
        ResolveNative(string name, bool input, bool output, CancellationToken cancellationToken)
    {
        var method = Resolve(name, input, output, cancellationToken);
        return (_channel, method.Invocation, method.Schema);
    }

    internal static IRpcCodec<SharpLinkNoResponse> Acknowledgement => AckCodec.Instance;

    private Method Resolve(string name, bool input, bool output, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var method = Find(name);
        EnsureOwner();
        if (method.Schema.CodecIdentity is null)
            throw Mismatch("This offline description has no method binding. Fetch the current schema.");
        var streamsOutput = method.Invocation.Kind is RpcMethodKind.ServerStreaming or RpcMethodKind.DuplexStreaming;
        if (method.Invocation.HasClientStreams != input || streamsOutput != output)
            throw Invalid($"The selected invocation shape does not match '{name}'.");
        return method;
    }

    // Offline views can inspect layouts. A live invocation additionally requires
    // the owner from the generated document, even if a cached entry was refreshed.
    private void EnsureOwner()
    {
        if (!_matchesOwner)
            throw Mismatch("This schema does not match the advertised assembly. Fetch the current schema.");
    }

    internal SchemaMethodDescriptor Lookup(string name) => Find(name).Schema;

    private Method Find(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return _methods.TryGetValue(name, out var method) ? method :
            throw new SharpLinkException(SharpLinkErrorCode.Unimplemented, $"No method named '{name}' in this contract.");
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

    private sealed record Method(SchemaMethodDescriptor Schema, RpcMethodDescriptor Invocation, IRpcCodec<byte[]> Response, ValueCodec[] Inputs);
    private static SharpLinkException Invalid(string message) => new(SharpLinkErrorCode.InvalidArgument, message);
    private static SharpLinkException Mismatch(string message) => new(SharpLinkErrorCode.FailedPrecondition, message);
}
