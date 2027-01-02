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
    private readonly HashSet<string> _forwardedKeys;
    private readonly Catalog _localCatalog = new();
    private readonly Session _local;
    private readonly List<Func<string, ValueTask>> _closeSessions = [];
    private SharpLinkRuntimeContext? _runtime;
    private long _reverseRequestSequence;
    private long _invocationSequence;
    private int _disposed;

    internal delegate ValueTask<ReadOnlyMemory<byte>> Invoke(
        Call call, ReadOnlyMemory<byte> arguments, OutputStream? stream);

    internal sealed record Route(SharpLinkContractSchema Schema, SchemaMethodDescriptor Method, Invoke Execute,
        bool Forwarded = false, SharpLinkSchemaEntry? Entry = null, bool PositionalScalar = false)
    {
        internal Func<Call, ValueTask<IAsyncDisposable>>? Acquire { get; init; }
        internal RpcMethodKind Kind => Method.IsOneWay || Method.Kind == SchemaMethodKind.OneWay
            ? RpcMethodKind.OneWay : SchemaChannelProjection.DescribeInvocation(Schema.ContractId, Method).Kind;
        internal bool HasInputs => Method.Streams is { Count: > 0 };
        internal bool HasOutput => Kind is RpcMethodKind.ServerStreaming or RpcMethodKind.DuplexStreaming;
    }

    /// <summary>Creates an independent gateway with its own admission policy.</summary>
    public JsonRpcBridgeDispatcher(JsonRpcBridgeOptions? options = null)
    {
        _options = options ?? new JsonRpcBridgeOptions();
        _options.Validate();
        _forwardedKeys = new(_options.ForwardedMetadataKeys, StringComparer.OrdinalIgnoreCase);
        _peers = _options.PeerRegistry switch
        {
            null => new SharpLinkPeerRegistry(),
            SharpLinkPeerRegistry registry => registry,
            _ => throw new ArgumentException("Use a built-in SharpLink peer registry.", nameof(options))
        };
        var policy = new SharpLinkAdmissionControlOptions();
        if (_options.ConfigureAdmission is { } configure)
            configure(policy);
        else
            policy.Global.UseConcurrency(256);
        _admission = SharpLinkAdmissionController.Create(policy, SharpLinkGeneratedAssemblyCatalog.CreateSnapshot());
        _local = new Session(this, LocalSessionId, null, trusted: true);
    }

    /// <summary>
    /// Gets this dispatcher's stable session ID for in-process messages.
    /// Services and rollout health use this ID until the dispatcher is disposed.
    /// </summary>
    public string LocalSessionId { get; } = $"jsonrpc:local:{Guid.NewGuid():N}";

    private string AllocateServerCallbackId() => $"s:{Interlocked.Increment(ref _reverseRequestSequence)}";

    /// <summary>Registers a generated discoverable contract on a caller-owned service instance.</summary>
    public void RegisterService<TContract>(TContract service) where TContract : class
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        ArgumentNullException.ThrowIfNull(service);
        var (schema, bytes, contract, methods) = ResolveContract<TContract>();
        _runtime ??= new SharpLinkRuntimeContextBuilder().Build();
        var stub = contract.StubFactory(RpcGeneratedCodecResolver.GetProvider(_runtime, typeof(TContract).Assembly));
        Register(schema, bytes, method =>
        {
            if (!stub.TryPrepareMethod(method.MethodId, out var prepared) ||
                prepared.Execute is null || prepared.Descriptor != methods[method.MethodId].Invocation)
                throw new InvalidOperationException("The generated contract does not match its schema.");
            return async (call, request, stream) =>
            {
                using var output = new BoundedWriter(_options.MaxJsonPayloadBytes);
                var bridge = new GeneratedBridge(call, stream);
                var entry = call.CreateGeneratedEntry(in prepared, _options.MaxMetadataBytes);
                await Call.YieldForExecution();
                call.ThrowIfCancellationRequested();
                await prepared.Execute(service, bridge, prepared.Descriptor, Interlocked.Increment(ref _invocationSequence),
                    new ReadOnlySequence<byte>(request), output, call.Token, in entry).ConfigureAwait(false);
                return output.WrittenMemory;
            };
        });
    }

    /// <summary>Mounts a live node registration on a named gateway endpoint. Each call pins one generation.</summary>
    public void RegisterService<TContract>(RpcService<TContract> registration, string endpoint)
        where TContract : class, IService
    {
        ArgumentNullException.ThrowIfNull(registration);
        ArgumentException.ThrowIfNullOrWhiteSpace(endpoint);
        var (schema, bytes, _, _) = ResolveContract<TContract>();
        lock (_localCatalog)
        {
            Register(schema, bytes, method => async (call, request, stream) =>
            {
                var lease = (RpcServiceCall<TContract>)call.NodeLease!;
                using var execution = call.BeginService();
                call.NodeLease = null; // The physical execution owns it, including a detached timeout.
                try
                {
                    var prepared = lease.Method;
                    var entry = call.CreateGeneratedEntry(in prepared, _options.MaxMetadataBytes);
                    using var output = new BoundedWriter(_options.MaxJsonPayloadBytes);
                    await Call.YieldForExecution();
                    call.ThrowIfCancellationRequested();
                    await lease.ExecuteAsync(new GeneratedBridge(call, stream),
                        Interlocked.Increment(ref _invocationSequence), new ReadOnlySequence<byte>(request), output,
                        execution.Token, in entry).ConfigureAwait(false);
                    return output.WrittenMemory;
                }
                finally
                {
                    call.EndService(execution);
                    await lease.ReleaseGatewayAsync(execution).ConfigureAwait(false);
                }
            });
            foreach (var method in schema.Methods)
            {
                var name = $"{schema.ContractName}.{method.Name}";
                _localCatalog.Routes[name] = _localCatalog.Routes[name] with
                {
                    Acquire = async call => await registration.AcquireGatewayAsync(endpoint, method.MethodId,
                        call.Context, call.Token, call.Notification, call.Cancellation, call).ConfigureAwait(false)
                };
            }
            _localCatalog.Schemas[schema.ContractName] = _localCatalog.Schemas[schema.ContractName] with
            {
                Permitted = identity => registration.DiscoverGateway(endpoint, identity, out _)
                    .Select(method => method.MethodId).ToHashSet()
            };
            _closeSessions.Add(registration.CloseGatewaySessionAsync);
        }
    }

    private async ValueTask CloseSessionAsync(string sessionId)
    {
        foreach (var close in _closeSessions) await close(sessionId).ConfigureAwait(false);
    }

    /// <summary>
    /// Forwards a discoverable contract through its caller-owned, prepared proxy. The upstream connection
    /// supplies its own authentication and service context. Only allowlisted metadata and the remaining budget propagate.
    /// </summary>
    public void RegisterProxy<TContract>(RpcProxy<TContract> proxy) where TContract : IService
    {
        ArgumentNullException.ThrowIfNull(proxy);
        var (schema, bytes, _, methods) = ResolveContract<TContract>();
        var codec = new PayloadCodec(_options.MaxJsonPayloadBytes);
        Register(schema, bytes, method => Forward(proxy.Channel, codec,
            methods[method.MethodId].Invocation, schema, method.ResponseTypeIndex), forwarded: true);
    }

    private Invoke Forward(IRpcContractChannel channel, PayloadCodec codec, RpcMethodDescriptor descriptor,
        SharpLinkContractSchema schema, int responseIndex)
    {
        var output = descriptor.Kind is RpcMethodKind.ServerStreaming or RpcMethodKind.DuplexStreaming
            ? SchemaChannelProjection.StreamOutput(schema, responseIndex, codec) : codec;
        return async (call, request, stream) =>
        {
            await Call.YieldForExecution();
            call.ThrowIfCancellationRequested();
            var metadata = call.Context.Metadata is { } supplied
                ? Metadata(supplied.Where(pair => _forwardedKeys.Contains(pair.Key)).ToList(), _options.MaxMetadataBytes)
                : null;
            var deadline = call.Context.Call.ParentDeadline;
            if (call.Upload is { } upload)
            {
                var inputs = new ForwardInputs(upload, codec);
                if (descriptor.Kind == RpcMethodKind.OneWay)
                {
                    await channel.InvokeOneWayAsync(descriptor, request, codec, inputs, metadata, call.Token, deadline)
                        .ConfigureAwait(false);
                    return default;
                }
                if (stream is null)
                    return await channel.InvokeClientStreamingAsync(descriptor, request, codec, codec, inputs,
                        metadata, call.Token, deadline).ConfigureAwait(false);
            }
            if (descriptor.Kind == RpcMethodKind.OneWay)
            {
                await channel.InvokeOneWayAsync(descriptor, request, codec, default(RpcNoClientStreams),
                    metadata, call.Token, deadline).ConfigureAwait(false);
                return default;
            }
            if (stream is null)
                return await channel.InvokeUnaryAsync(descriptor, request, codec, codec, metadata,
                    call.Token, deadline).ConfigureAwait(false);
            var responses = call.Upload is { } duplex
                ? channel.InvokeDuplexStreamingAsync(descriptor, request, codec, output, new ForwardInputs(duplex, codec),
                    metadata, call.Token, deadline)
                : channel.InvokeServerStreamingAsync(descriptor, request, codec, output, metadata, call.Token, deadline);
            await foreach (var item in responses.WithCancellation(call.Token).ConfigureAwait(false))
            {
                await stream.WaitForCreditAsync(call.Token).ConfigureAwait(false);
                await stream.SendItemAsync(item, call.Token).ConfigureAwait(false);
                // The transport committed this item. Do not pull another one after cancellation.
                call.ThrowIfCancellationRequested();
            }
            return default;
        };
    }

    private sealed class PayloadCodec(int maximum) : IRpcCodec<ReadOnlyMemory<byte>>
    {
        public void Serialize(in ReadOnlyMemory<byte> value, IBufferWriter<byte> buffer)
            => buffer.Write(value.Span);

        public ReadOnlyMemory<byte> Deserialize(in ReadOnlySequence<byte> buffer)
            => buffer.Length > maximum ? throw Limit() : buffer.ToArray();
    }

    private static (SharpLinkContractSchema Schema, byte[] Bytes, SharpLinkGeneratedContractDescriptor Contract,
        Dictionary<long, SharpLinkGeneratedMethodDescriptor> Methods) ResolveContract<TContract>()
    {
        var bytes = SharpLinkGeneratedSchemas.Get<TContract>();
        if (bytes.IsEmpty)
            throw new ArgumentException("A generated [SharpLinkDiscoverable] contract is required.");
        var schema = SharpLinkSchemaCodec.Decode(bytes);
        var contract = SharpLinkGeneratedAssemblyCatalog.CreateSnapshot()
            .SelectMany(static manifest => manifest.Contracts)
            .Single(item => item.ContractType == typeof(TContract) && item.ContractId == schema.ContractId);
        if (!MatchesContractName(contract, schema))
            throw new InvalidOperationException($"The schema name does not match generated contract '{contract.ContractName}'.");

        // A manifest may contain additional, unpublished methods. Check every published route
        // against the same descriptor snapshot used to prepare the stub or forward the call.
        var methods = contract.Methods.ToDictionary(static item => item.MethodId);
        foreach (var method in schema.Methods)
        {
            if (!methods.TryGetValue(method.MethodId, out var declared) || declared.Name != method.Name ||
                declared.SignatureHash != method.SignatureHash ||
                declared.Invocation != SchemaChannelProjection.DescribeInvocation(schema.ContractId, method))
                throw new InvalidOperationException(
                    $"Schema method '{schema.ContractName}.{method.Name}' does not match the generated manifest.");
        }
        return (schema, bytes.ToArray(), contract, methods);
    }

    private static bool MatchesContractName(SharpLinkGeneratedContractDescriptor contract, SharpLinkContractSchema schema)
    {
        var fullName = contract.ContractName.Replace('+', '.');
        var separator = fullName.LastIndexOf('.');
        var name = fullName[(separator + 1)..];
        var scope = separator < 0 ? "" : fullName[..separator];
        // 4.0 wrote the unescaped symbol name and omitted containing types from the namespace.
        if (name != schema.ContractName && !(name.StartsWith('@') && name[1..] == schema.ContractName))
            return false;
        return scope == schema.Namespace || contract.ContractType.IsNested &&
            (contract.ContractType.Namespace ?? "") == schema.Namespace.Replace("@", "", StringComparison.Ordinal) &&
            (schema.Namespace.Length == 0 || scope.StartsWith(schema.Namespace + ".", StringComparison.Ordinal));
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
            return async (call, request, _) =>
            {
                await Call.YieldForExecution();
                call.ThrowIfCancellationRequested();
                return await handler(request, call.Token).ConfigureAwait(false);
            };
        }, binaryHandlers: true);
    }

    private static bool IsScalarRequest(SharpLinkContractSchema schema, int index)
    {
        if (index < 0) return false;
        // The validated type graph is acyclic. A nullable wrapper can contain
        // a collection or DTO whose positional array must remain intact.
        var type = schema.Types[index];
        while (type.Kind is SchemaTypeKind.Nullable or SchemaTypeKind.GeneratedNullable or SchemaTypeKind.BuiltInNullable)
            type = schema.Types[type.ElementTypeIndex];
        return type.Kind is not (SchemaTypeKind.Arguments or SchemaTypeKind.Struct or SchemaTypeKind.GeneratedStruct or
            SchemaTypeKind.GeneratedClass or SchemaTypeKind.Array or SchemaTypeKind.GeneratedArray or
            SchemaTypeKind.Map or SchemaTypeKind.GeneratedMap);
    }

    private void Register(SharpLinkContractSchema schema, byte[] bytes, Func<SchemaMethodDescriptor, Invoke?> bind,
        bool forwarded = false, bool binaryHandlers = false)
    {
        lock (_localCatalog)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            if (_mount is not null)
                throw new InvalidOperationException("Register local services before mounting remote schemas.");
            Register(_localCatalog, schema.ContractName, schema, bytes, bind, forwarded, binaryHandlers: binaryHandlers);
        }
    }

    private static void Register(Catalog catalog, string contract, SharpLinkContractSchema schema, byte[] bytes,
        Func<SchemaMethodDescriptor, Invoke?> bind, bool forwarded, SharpLinkSchemaEntry? entry = null,
        bool binaryHandlers = false)
    {
        var routes = new Dictionary<string, Route>(StringComparer.Ordinal);
        foreach (var method in schema.Methods)
        {
            if (bind(method) is not { } invoke) continue;
            var name = $"{contract}.{method.Name}";
            if (name.StartsWith("$/", StringComparison.Ordinal) || name.StartsWith("sharplink.schema.", StringComparison.Ordinal)
                || name is "sharplink.capabilities" or "sharplink.stream.open" || catalog.Routes.ContainsKey(name))
                throw new ArgumentException("Reserved or duplicate JSON-RPC method name.", nameof(schema));
            routes.Add(name, new Route(schema, method, invoke, forwarded, entry,
                PositionalScalar: binaryHandlers && IsScalarRequest(schema, method.RequestTypeIndex)));
        }
        // 4.0 readers reject unknown root members. Prepare both representations from the
        // validated snapshot once, sharing the same buffer when the manifest has no extension.
        var legacy = schema.Enums is null ? bytes : SharpLinkSchemaCodec.Encode(schema with { Enums = null });
        catalog.Schemas.Add(contract, new(legacy, bytes, entry, routes.Keys.Order(StringComparer.Ordinal).ToArray()));
        foreach (var pair in routes)
            catalog.Routes.Add(pair.Key, pair.Value);
    }

    /// <summary>
    /// Processes a message from one trusted in-process peer. Calls share a cancellation domain.
    /// Network transports authenticate separately and isolate each connection.
    /// </summary>
    public ValueTask<byte[]?> HandleMessageAsync(
        ReadOnlyMemory<byte> utf8Request, CancellationToken transportCancellation = default)
        => _local.DispatchAsync(utf8Request, transportCancellation);

    private static bool EmptyParameters(JsonElement parameters)
        => parameters.ValueKind == JsonValueKind.Undefined ||
           parameters.ValueKind == JsonValueKind.Array && parameters.GetArrayLength() == 0 ||
           parameters.ValueKind == JsonValueKind.Object && !parameters.EnumerateObject().Any();

    private static bool CheckPolicy(Func<SharpLinkAuthenticationContext?, string, bool>? policy,
        SharpLinkAuthenticationContext? identity, string name)
    {
        try { return policy?.Invoke(identity, name) ?? true; }
        catch (Exception)
        {
            // A policy failure must never disclose its inputs, even in detailed error mode.
            throw new SharpLinkException(SharpLinkErrorCode.AuthorizationDenied, "Access denied.");
        }
    }

    private byte[] Discover(Session session, string method, JsonElement id, JsonElement parameters)
    {
        if (!_options.EnableSchemaIntrospection)
            throw new SharpLinkException(SharpLinkErrorCode.Unimplemented, "Schema discovery is disabled.");
        if (!session.Trusted && session.Authentication is null)
            throw new SharpLinkException(SharpLinkErrorCode.AuthenticationRejected, "Authentication required.");

        var catalog = CurrentCatalog;
        bool Visible(string name, out HashSet<long>? permitted)
        {
            permitted = null;
            if (!CheckPolicy(_options.CanDiscover, session.Authentication, name)) return false;
            permitted = catalog.Schemas[name].Permitted?.Invoke(session.Authentication);
            return permitted is not { Count: 0 };
        }
        return Message(_options.MaxJsonPayloadBytes, id, writer =>
        {
            if (method == "sharplink.schema.list")
            {
                if (!EmptyParameters(parameters)) throw Invalid();
                writer.WriteStartArray("result");
                foreach (var name in catalog.Schemas.Keys.Order(StringComparer.Ordinal))
                    if (catalog.IsCurrent(catalog.Schemas[name].Entry) && Visible(name, out _)) writer.WriteStringValue(name);
                writer.WriteEndArray();
                return;
            }

            var methodsOnly = method == "sharplink.schema.methods";
            var (requested, includeEnumMembers) = ReadSchemaQuery(parameters, methodsOnly);
            if (!catalog.Schemas.TryGetValue(requested, out var documents) ||
                !catalog.IsCurrent(documents.Entry) || !Visible(requested, out var permitted))
                throw new SharpLinkException(SharpLinkErrorCode.NotFound, "Unknown contract.");
            if (methodsOnly)
            {
                // The document can describe unbound methods. Only advertise real
                // routes supported by this transport, with the caller's own policy.
                writer.WriteStartArray("result");
                foreach (var name in documents.Methods)
                {
                    var route = catalog.Routes[name];
                    if (permitted?.Contains(route.Method.MethodId) == false ||
                        (route.HasInputs || route.HasOutput) && !session.NegotiatedStreams)
                        continue;
                    if (CheckPolicy(_options.Authorize, session.Authentication, name))
                        writer.WriteStringValue(name);
                }
                writer.WriteEndArray();
                return;
            }
            writer.WritePropertyName("result");
            // Reserve the outer closing brace. Optional metadata must not make an otherwise
            // deliverable schema fail the per-response budget.
            var remaining = _options.MaxJsonPayloadBytes - writer.BytesCommitted - writer.BytesPending - 1;
            var bytes = includeEnumMembers && documents.WithEnumMembers.Length <= remaining
                ? documents.WithEnumMembers : documents.Legacy;
            if (permitted != null) bytes = SchemaVisibility.Project(bytes, permitted);
            writer.WriteRawValue(bytes, skipInputValidation: true);
        });
    }

    private static (string Contract, bool IncludeEnumMembers) ReadSchemaQuery(JsonElement parameters, bool methodsOnly)
    {
        JsonElement contract;
        JsonElement include = default;
        if (parameters.ValueKind == JsonValueKind.Array && parameters.GetArrayLength() is 1 or 2)
        {
            contract = parameters[0];
            if (parameters.GetArrayLength() == 2) include = parameters[1];
        }
        else if (parameters.ValueKind == JsonValueKind.Object && parameters.TryGetProperty("contract", out contract))
        {
            var count = parameters.TryGetProperty("includeEnumMembers", out include) ? 2 : 1;
            if (parameters.EnumerateObject().Count() != count) throw Invalid();
        }
        else throw Invalid();

        if (contract.ValueKind != JsonValueKind.String || methodsOnly && include.ValueKind != JsonValueKind.Undefined ||
            include.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.True or JsonValueKind.False))
            throw Invalid();
        return (contract.GetString()!, include.ValueKind == JsonValueKind.True);
    }

    private async ValueTask AdmitAsync(Route? route, Call call, int bytes)
    {
        var identity = call.Context;
        var request = new SharpLinkAdmissionContext(route?.Schema.ContractId ?? 0, route?.Method.MethodId ?? 0,
            route?.Kind ?? RpcMethodKind.Unary, identity.SessionId, identity.Authentication, identity.Metadata);
        var server = route?.Forwarded == true ? null : _options.AdmissionServer as SharpLinkServer;
        if (server is { IsRunningForCallAdmission: false }) throw Unavailable();
        call.Lease = await AcquireAsync(_admission, request, bytes, call).ConfigureAwait(false);
        if (server is null) return;

        // Pin exactly one live generation. In particular, an update cannot reclaim a
        // queue or limiter while a cancelled JSON request is still running user code.
        var program = server.CaptureAdmissionProgram(Interlocked.Increment(ref _invocationSequence));
        call.Program = program;
        if (!server.IsRunningForCallAdmission) throw Unavailable();
        if (program is null) return;
        call.SharedLease = await AcquireAsync(program.Controller, request, bytes, call).ConfigureAwait(false);
        if (!server.IsRunningForCallAdmission) throw Unavailable();

        static SharpLinkException Unavailable()
            => new(SharpLinkErrorCode.Unavailable, "The admission server is not running.");
    }

    private static async ValueTask<AdmissionLease?> AcquireAsync(SharpLinkAdmissionController admission,
        SharpLinkAdmissionContext request, int bytes, Call call)
    {
        var queue = request.MethodKind != RpcMethodKind.OneWay || admission.QueueOneWayCalls;
        var deadline = call.Context.LocalRpcDeadline;
        var clock = admission.Kernel.TimeProvider;
        if (!ReferenceEquals(clock, TimeProvider.System))
            deadline = RpcDeadline.Create(deadline.GetRemaining(TimeProvider.System), clock);
        var decision = await admission.AcquireAsync(request, bytes, queue, deadline, call.Token).ConfigureAwait(false);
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
            => call.ThrowIfCancellationRequested();

        public IAsyncEnumerable<T> CreateInboundStream<T>(long requestId, ushort streamId, IRpcCodec<T> codec,
            bool payloadNullable, CancellationToken cancellationToken, SharpLinkCallContextSnapshot? callContext = null)
            => (call.Upload ?? throw Invalid()).ReadAsync(streamId, codec, payloadNullable, cancellationToken);

        public async ValueTask PumpOutboundStreamAsync<T>(long requestId, ushort streamId, IAsyncEnumerable<T> stream,
            IRpcCodec<T> codec, RpcMethodDescriptor method, CancellationToken cancellationToken,
            SharpLinkCallContextSnapshot? callContext = null)
        {
            if (output is null) throw Invalid();
            using var writer = new BoundedWriter(output.Limit);
            await foreach (var item in stream.WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!method.ResponseNullable && default(T) is null && item is null)
                    throw new SharpLinkException(SharpLinkErrorCode.Internal,
                        "A non-nullable RPC stream response was null.");
                await output.WaitForCreditAsync(cancellationToken).ConfigureAwait(false);
                writer.Clear();
                codec.Serialize(item, writer);
                await output.SendItemAsync(writer.WrittenMemory, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
            }
        }
    }

    /// <summary>Releases admission and generated codec resources. Services remain caller-owned.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try
        {
            try { await StopMountAsync().ConfigureAwait(false); }
            finally
            {
                await StopPeersAsync().ConfigureAwait(false);
                await CloseSessionAsync(LocalSessionId).ConfigureAwait(false);
            }
        }
        finally
        {
            try { await _admission.DisposeAsync().ConfigureAwait(false); }
            finally { _runtime?.Dispose(); }
        }
    }
}
