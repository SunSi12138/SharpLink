using SharpLink.Runtime;
using static SharpLink.Interop.JsonRpc.JsonRpcWire;

namespace SharpLink.Interop.JsonRpc;

/// <summary>
/// Dispatches JSON-RPC 2.0 requests to schema-bound binary handlers or generated SharpLink services.
/// Configure registrations before serving traffic and dispose the dispatcher after closing the transports.
/// </summary>
public sealed partial class JsonRpcBridgeDispatcher : IAsyncDisposable
{
    private readonly JsonRpcBridgeOptions _options;
    private readonly SharpLinkAdmissionController _admission;
    private readonly Dictionary<string, byte[]> _schemas = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Route> _routes = new(StringComparer.Ordinal);
    private readonly Session _local;
    private SharpLinkRuntimeContext? _runtime;
    private long _reverseRequestSequence;
    private long _invocationSequence;
    private int _disposed;

    internal delegate ValueTask<ReadOnlyMemory<byte>> Invoke(
        Call call, ReadOnlyMemory<byte> arguments, OutputStream? stream);

    internal sealed record Route(SharpLinkContractSchema Schema, SchemaMethodDescriptor Method, Invoke Execute)
    {
        internal RpcMethodKind Kind => Method.IsOneWay || Method.Kind == SchemaMethodKind.OneWay
            ? RpcMethodKind.OneWay
            : Method.Kind == SchemaMethodKind.ServerStream ? RpcMethodKind.ServerStreaming : RpcMethodKind.Unary;
    }

    /// <summary>Creates an independent gateway with its own admission policy.</summary>
    public JsonRpcBridgeDispatcher(JsonRpcBridgeOptions? options = null)
    {
        _options = options ?? new JsonRpcBridgeOptions();
        _options.Validate();
        var policy = new SharpLinkAdmissionControlOptions();
        if (_options.ConfigureAdmission is { } configure)
            configure(policy);
        else
            policy.Global.UseConcurrency(256);
        _admission = SharpLinkAdmissionController.Create(policy, SharpLinkGeneratedAssemblyCatalog.CreateSnapshot());
        _local = new Session(this, "local", null, trusted: true);
    }

    /// <summary>Allocates an ID in the reserved server callback domain.</summary>
    public string AllocateServerCallbackId() => $"s:{Interlocked.Increment(ref _reverseRequestSequence)}";

    /// <summary>Registers a generated discoverable contract on a caller-owned service instance.</summary>
    public void RegisterService<TContract>(TContract service) where TContract : class
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        ArgumentNullException.ThrowIfNull(service);
        var (schema, bytes, contract) = ResolveContract<TContract>();
        _runtime ??= new SharpLinkRuntimeContextBuilder().Build();
        var stub = contract.StubFactory(RpcGeneratedCodecResolver.GetProvider(_runtime, typeof(TContract)));
        Register(schema, bytes, method =>
        {
            if (method.Kind is not (SchemaMethodKind.Unary or SchemaMethodKind.OneWay or SchemaMethodKind.ServerStream))
                return null;
            if (!stub.TryPrepareMethod(method.MethodId, out var prepared))
                throw new InvalidOperationException("The generated contract does not match its schema.");
            if (prepared.Descriptor.HasClientStreams)
                return null;
            return async (call, request, stream) =>
            {
                using var output = new BoundedWriter(_options.MaxJsonPayloadBytes);
                var bridge = new GeneratedBridge(call, stream);
                var entry = new RpcGeneratedEntryDeadline(call.Context, default);
                await prepared.Execute(service, bridge, prepared.Descriptor, Interlocked.Increment(ref _invocationSequence),
                    new ReadOnlySequence<byte>(request), output, call.Token, in entry).ConfigureAwait(false);
                return output.WrittenMemory;
            };
        });
    }

    /// <summary>
    /// Forwards a discoverable contract through its caller-owned, prepared proxy. The upstream connection
    /// supplies its own authentication and service context. Only metadata and the remaining budget propagate.
    /// </summary>
    public void RegisterProxy<TContract>(RpcProxy<TContract> proxy) where TContract : IService
    {
        ArgumentNullException.ThrowIfNull(proxy);
        var (schema, bytes, contract) = ResolveContract<TContract>();
        var channel = proxy.Channel;
        var codec = new PayloadCodec(_options.MaxJsonPayloadBytes);
        Register(schema, bytes, method =>
        {
            var descriptor = contract.Methods.Single(item => item.MethodId == method.MethodId).Invocation;
            if (descriptor.HasClientStreams)
                return null;
            return async (call, request, stream) =>
            {
                var metadata = call.Context.Metadata;
                var deadline = call.Context.Call.ParentDeadline;
                if (descriptor.Kind == RpcMethodKind.OneWay)
                {
                    await channel.InvokeOneWayAsync(descriptor, request, codec, default(RpcNoClientStreams),
                        metadata, call.Token, deadline).ConfigureAwait(false);
                    return default;
                }
                if (stream is null)
                    return await channel.InvokeUnaryAsync(descriptor, request, codec, codec, metadata,
                        call.Token, deadline).ConfigureAwait(false);
                var responses = channel.InvokeServerStreamingAsync(descriptor, request, codec, codec, metadata,
                    call.Token, deadline);
                await foreach (var item in responses.WithCancellation(call.Token).ConfigureAwait(false))
                {
                    await stream.WaitForCreditAsync(call.Token).ConfigureAwait(false);
                    await stream.SendItemAsync(item, call.Token).ConfigureAwait(false);
                }
                return default;
            };
        });
    }

    private sealed class PayloadCodec(int maximum) : IRpcCodec<ReadOnlyMemory<byte>>
    {
        public void Serialize(in ReadOnlyMemory<byte> value, IBufferWriter<byte> buffer)
            => buffer.Write(value.Span);

        public ReadOnlyMemory<byte> Deserialize(in ReadOnlySequence<byte> buffer)
            => buffer.Length > maximum ? throw Limit() : buffer.ToArray();
    }

    private static (SharpLinkContractSchema Schema, byte[] Bytes, SharpLinkGeneratedContractDescriptor Contract)
        ResolveContract<TContract>()
    {
        var bytes = SharpLinkGeneratedSchemas.Get<TContract>();
        if (bytes.IsEmpty)
            throw new ArgumentException("A generated [SharpLinkDiscoverable] contract is required.");
        var schema = SharpLinkSchemaCodec.Decode(bytes);
        var contract = SharpLinkGeneratedAssemblyCatalog.CreateSnapshot()
            .SelectMany(static manifest => manifest.Contracts)
            .Single(item => item.ContractType == typeof(TContract) && item.ContractId == schema.ContractId);
        return (schema, bytes.ToArray(), contract);
    }

    /// <summary>Registers a validated schema and selected unary or one-way binary handlers.</summary>
    public void RegisterContract(
        SharpLinkContractSchema schema,
        IReadOnlyDictionary<string, Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask<ReadOnlyMemory<byte>>>> handlers,
        SharpLinkSchemaValidationOptions? validationOptions = null)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(handlers);
        var bytes = SharpLinkSchemaCodec.Encode(schema, validationOptions);
        Register(SharpLinkSchemaCodec.Decode(bytes, validationOptions), bytes, method =>
        {
            if (!handlers.TryGetValue(method.Name, out var handler)) return null;
            if (method.Kind is not (SchemaMethodKind.Unary or SchemaMethodKind.OneWay) || method.Streams is { Count: > 0 })
                throw new ArgumentException("Use a generated service for streaming methods.", nameof(handlers));
            return (call, request, _) => handler(request, call.Token);
        });
    }

    private void Register(SharpLinkContractSchema schema, byte[] bytes, Func<SchemaMethodDescriptor, Invoke?> bind)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        var routes = new Dictionary<string, Route>(StringComparer.Ordinal);
        foreach (var method in schema.Methods)
        {
            if (bind(method) is not { } invoke) continue;
            var name = $"{schema.ContractName}.{method.Name}";
            if (name.StartsWith("$/", StringComparison.Ordinal) || name.StartsWith("sharplink.schema.", StringComparison.Ordinal)
                || _routes.ContainsKey(name))
                throw new ArgumentException("Reserved or duplicate JSON-RPC method name.", nameof(schema));
            routes.Add(name, new Route(schema, method, invoke));
        }
        _schemas.Add(schema.ContractName, bytes);
        foreach (var pair in routes)
            _routes.Add(pair.Key, pair.Value);
    }

    /// <summary>
    /// Processes a message from one trusted in-process peer. Calls share a cancellation domain.
    /// Network transports authenticate separately and isolate each connection.
    /// </summary>
    public ValueTask<byte[]?> HandleMessageAsync(
        ReadOnlyMemory<byte> utf8Request, CancellationToken transportCancellation = default)
        => _local.DispatchAsync(utf8Request, transportCancellation);

    private byte[] Discover(Session session, string method, JsonElement id, JsonElement parameters)
    {
        if (!_options.EnableSchemaIntrospection)
            throw new SharpLinkException(SharpLinkErrorCode.Unimplemented, "Schema discovery is disabled.");
        if (!session.Trusted && _options.Authenticator is null)
            throw new SharpLinkException(SharpLinkErrorCode.AuthenticationRejected, "Authentication required.");

        bool Visible(string name) => _options.CanDiscover?.Invoke(session.Authentication, name) ?? true;
        return Message(_options.MaxJsonPayloadBytes, id, writer =>
        {
            if (method == "sharplink.schema.list")
            {
                writer.WriteStartArray("result");
                foreach (var name in _schemas.Keys.Order(StringComparer.Ordinal))
                    if (Visible(name)) writer.WriteStringValue(name);
                writer.WriteEndArray();
                return;
            }

            if (parameters.ValueKind != JsonValueKind.Object || !parameters.TryGetProperty("contract", out var contract)
                || contract.ValueKind != JsonValueKind.String) throw Invalid();
            var requested = contract.GetString()!;
            if (!_schemas.TryGetValue(requested, out var bytes) || !Visible(requested))
                throw new SharpLinkException(SharpLinkErrorCode.NotFound, "Unknown contract.");
            writer.WritePropertyName("result");
            writer.WriteRawValue(bytes, skipInputValidation: true);
        });
    }

    private async ValueTask<AdmissionLease?> AdmitAsync(Route? route, Call call, int bytes)
    {
        var identity = call.Context;
        var request = new SharpLinkAdmissionContext(route?.Schema.ContractId ?? 0, route?.Method.MethodId ?? 0,
            route?.Kind ?? RpcMethodKind.Unary, identity.SessionId, identity.Authentication, identity.Metadata);
        var queue = route?.Kind != RpcMethodKind.OneWay || _admission.QueueOneWayCalls;
        var decision = await _admission.AcquireAsync(request, bytes, queue, identity.LocalRpcDeadline, call.Token)
            .ConfigureAwait(false);
        if (decision.IsAcquired) return decision.Lease;
        var detail = decision.ErrorCode != SharpLinkErrorCode.ResourceExhausted ? (ushort)0 : decision.Reason switch
        {
            "concurrency" => SharpLinkErrorDetails.ResourceExhausted.AdmissionConcurrency,
            "rate" => SharpLinkErrorDetails.ResourceExhausted.AdmissionRate,
            "queue_count" or "queue_bytes" => SharpLinkErrorDetails.ResourceExhausted.AdmissionQueue,
            "partition_capacity" => SharpLinkErrorDetails.ResourceExhausted.AdmissionPartitionCapacity,
            _ => SharpLinkErrorDetails.ResourceExhausted.AdmissionOther
        };
        throw new SharpLinkException(decision.ErrorCode, detail, "Server admission rejected the call.");
    }

    private sealed class GeneratedBridge(Call call, OutputStream? output) : IRpcGeneratedServerBridge
    {
        public void EnsureUserCodeEntry(long requestId, SharpLinkCallContextSnapshot? callContext = null)
            => call.Token.ThrowIfCancellationRequested();

        public IAsyncEnumerable<T> CreateInboundStream<T>(long requestId, ushort streamId, IRpcCodec<T> codec,
            bool payloadNullable, CancellationToken cancellationToken, SharpLinkCallContextSnapshot? callContext = null)
            => throw new SharpLinkException(SharpLinkErrorCode.Unimplemented, "Client streams are unsupported.");

        public async ValueTask PumpOutboundStreamAsync<T>(long requestId, ushort streamId, IAsyncEnumerable<T> stream,
            IRpcCodec<T> codec, RpcMethodDescriptor method, CancellationToken cancellationToken,
            SharpLinkCallContextSnapshot? callContext = null)
        {
            if (output is null) throw Invalid();
            using var writer = new BoundedWriter(output.Limit);
            await foreach (var item in stream.WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                await output.WaitForCreditAsync(cancellationToken).ConfigureAwait(false);
                writer.Clear();
                codec.Serialize(item, writer);
                await output.SendItemAsync(writer.WrittenMemory, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Releases admission and generated codec resources. Services remain caller-owned.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { await _admission.DisposeAsync().ConfigureAwait(false); }
        finally { _runtime?.Dispose(); }
    }
}
