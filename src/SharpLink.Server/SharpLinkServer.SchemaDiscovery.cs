using System.Runtime.CompilerServices;

namespace SharpLink.Server;

/// <summary>Explicit publication and authorization policy for the native schema inventory.</summary>
public sealed class SharpLinkSchemaIntrospectionOptions
{
    private readonly HashSet<SchemaContractKey> _types = [];
    private readonly HashSet<long> _ids = [];

    /// <summary>Required synchronous authorization check on the authenticated connection identity.</summary>
    /// <remarks>The check runs once per query. It should be quick and must not wait for another RPC.</remarks>
    public Func<SharpLinkAuthenticationContext, bool>? Authorize { get; set; }

    /// <summary>Maximum UTF-8 schema document size in bytes, up to 256 KiB.</summary>
    public int MaxSchemaBytes { get; set; } = ContractBindingWire.MaxSchemaBytes;

    /// <summary>Maximum number of entries returned by a list operation, up to 512.</summary>
    public int MaxContracts { get; set; } = ContractBindingWire.MaxSchemaContracts;

    /// <summary>Publishes a generated schema only for this exact registered contract type.</summary>
    /// <remarks>Unloading the contract does not authorize another type with the same name or ID.</remarks>
    public void Allow<TContract>() where TContract : class, IService
        => _types.Add(SchemaContractKey.For(typeof(TContract)));

    /// <summary>Publishes the currently registered generation of a contract, including dynamic replacements.</summary>
    public void Allow(long contractId)
    {
        ArgumentOutOfRangeException.ThrowIfZero(contractId);
        _ids.Add(contractId);
    }

    internal SchemaPublication Freeze()
    {
        if (Authorize is not { } authorize)
            throw new InvalidOperationException("Schema introspection requires an explicit authorization check.");
        if (MaxSchemaBytes is <= 0 or > ContractBindingWire.MaxSchemaBytes)
            throw new ArgumentOutOfRangeException(nameof(MaxSchemaBytes));
        if (MaxContracts is <= 0 or > ContractBindingWire.MaxSchemaContracts)
            throw new ArgumentOutOfRangeException(nameof(MaxContracts));
        if (_types.Count + _ids.Count is 0 or > ContractBindingWire.MaxSchemaContracts)
            throw new InvalidOperationException("Allow between one and 512 contracts for schema introspection.");
        return new SchemaPublication(authorize, _types.ToFrozenSet(), _ids.ToFrozenSet(), MaxSchemaBytes, MaxContracts);
    }
}

// Both the builder and the live server retain the frozen policy. Keep only opaque
// tokens there. The weak table compares Type instances by reference, and a token
// never points back to its Type, assembly or collectible load context.
internal sealed class SchemaContractKey
{
    private static readonly ConditionalWeakTable<Type, SchemaContractKey> Keys = new();

    private SchemaContractKey() { }

    internal static SchemaContractKey For(Type contract)
        => Keys.GetValue(contract, static _ => new SchemaContractKey());

    internal static bool Matches(Type contract, FrozenSet<SchemaContractKey> allowed)
        => Keys.TryGetValue(contract, out var key) && allowed.Contains(key);
}

internal sealed record SchemaPublication(Func<SharpLinkAuthenticationContext, bool> Authorize,
    FrozenSet<SchemaContractKey> Types, FrozenSet<long> Ids, int MaxSchemaBytes, int MaxContracts);

public sealed partial class SharpLinkServerBuilder
{
    private SchemaPublication? _schemaPublication;

    /// <summary>Enables native List/Get for authorized peers and explicitly allowed discoverable services.</summary>
    /// <remarks>
    /// Disabled by default. The handshake must supply an unexpired authentication context.
    /// Neither the allowlist nor a successful query grants permission to invoke a service.
    /// </remarks>
    public SharpLinkServerBuilder EnableSchemaIntrospection(Action<SharpLinkSchemaIntrospectionOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        Configure(() =>
        {
            var options = new SharpLinkSchemaIntrospectionOptions();
            configure(options);
            _schemaPublication = options.Freeze();
        });
        return this;
    }
}

internal sealed partial class ServiceRegistration
{
    private ISharpLinkGeneratedSchemaManifest? _schemaSource;

    internal SharpLinkSchemaEntry SchemaEntry =>
        new(_contractDescriptor.ContractId, _contractDescriptor.ContractName, RegisteredContractFingerprint);

    internal bool TryReadGeneratedSchema(bool includeEnumMembers, int capacity, out ReadOnlySpan<byte> schema)
    {
        schema = default;
        if (_schemaSource is not { } source) return true;
        if (includeEnumMembers)
        {
            schema = source.GetSchemaWithEnumMembers(ContractType);
            if (schema.Length <= capacity) return true;
        }

        // Only an optional declaration may be omitted. Never trim a document or
        // silently hide an oversized publication from an otherwise valid list.
        var original = source.GetSchema(ContractType);
        if (original.Length > capacity || (original.IsEmpty && !schema.IsEmpty)) return false;
        schema = original;
        return true;
    }
}

internal sealed partial class SharpLinkServer
{
    internal SchemaPublication? SchemaPolicy { get; init; }

    private async ValueTask HandleSchemaQueryAsync(ServerConnectionState connection, ulong operation,
        long contractId, CancellationToken ct)
    {
        var result = connection.Session.AcceptServerInventoryQuery(operation)
            ? ReadPublishedSchemas(connection, contractId)
            : SchemaInventoryResult.Failure(SharpLinkErrorCode.Unavailable);
        using var timer = new CancellationTokenSource(RpcSession.ContractBindingTimeout, _runtimeContext.TimeProvider);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct, timer.Token);
        await connection.Session.SendSchemaReplyAsync(operation, result, budget.Token).ConfigureAwait(false);
    }

    private SchemaInventoryResult ReadPublishedSchemas(ServerConnectionState connection, long contractId)
    {
        if (SchemaPolicy is not { } policy)
            return SchemaInventoryResult.Failure(SharpLinkErrorCode.Unimplemented);
        if (connection.AuthenticationContext is not { } auth)
            return SchemaInventoryResult.Failure(SharpLinkErrorCode.AuthenticationRejected);
        if (auth.IsExpired(_runtimeContext.TimeProvider.GetUtcNow()))
            return SchemaInventoryResult.Failure(SharpLinkErrorCode.AuthenticationExpired);
        try
        {
            if (!policy.Authorize(auth))
                return SchemaInventoryResult.Failure(SharpLinkErrorCode.AuthorizationDenied);
        }
        catch (Exception)
        {
            // Do not disclose application exception details or run a failed policy a second time.
            return SchemaInventoryResult.Failure(SharpLinkErrorCode.AuthorizationDenied);
        }

        // Snapshot registrations only. Neither the policy nor generated manifest code runs under
        // the publication lock. An overlapping replacement invalidates the whole read.
        var selected = new List<ServiceRegistration>();
        long generation;
        lock (_registryGate)
        {
            if (CurrentState != ServerState.Running || connection.LifecycleState != ServerConnectionLifecycleState.Ready)
                return SchemaInventoryResult.Failure(SharpLinkErrorCode.Unavailable);
            generation = _registryGeneration;
            foreach (var (id, service) in Volatile.Read(ref _services))
            {
                if ((contractId == 0 || id == contractId) && service.AcceptsCalls &&
                    (policy.Ids.Contains(id) || SchemaContractKey.Matches(service.ContractType, policy.Types)))
                    selected.Add(service);
            }
        }

        var entries = new List<SharpLinkSchemaEntry>();
        ReadOnlyMemory<byte> document = default;
        var includeEnumMembers = (connection.Session.NegotiatedCapabilities & ProtocolV2Capabilities.SchemaEnumMembers) != 0;
        var replyCapacity = connection.Session.InventoryPayloadCapacity;
        foreach (var service in selected)
        {
            // List and Get must agree on whether a complete single-document reply can be sent.
            var entry = service.SchemaEntry;
            var capacity = Math.Min(policy.MaxSchemaBytes,
                ContractBindingWire.GetSchemaDocumentCapacity(entry.ContractName, replyCapacity));
            if (!service.TryReadGeneratedSchema(includeEnumMembers, capacity, out var schema))
                return SchemaInventoryResult.Failure(SharpLinkErrorCode.ResourceExhausted);
            if (schema.IsEmpty)
                continue;
            if (entries.Count == policy.MaxContracts)
                return SchemaInventoryResult.Failure(SharpLinkErrorCode.ResourceExhausted);
            entries.Add(entry);
            if (contractId != 0)
                document = schema.ToArray();
        }

        if (auth.IsExpired(_runtimeContext.TimeProvider.GetUtcNow()))
            return SchemaInventoryResult.Failure(SharpLinkErrorCode.AuthenticationExpired);
        lock (_registryGate)
        {
            if (generation != _registryGeneration || CurrentState != ServerState.Running ||
                connection.LifecycleState != ServerConnectionLifecycleState.Ready ||
                selected.Exists(static service => !service.AcceptsCalls))
                return SchemaInventoryResult.Failure(SharpLinkErrorCode.Unavailable);
        }
        // A missing contract, an unmarked contract and a non-published contract look identical.
        if (contractId != 0 && entries.Count == 0)
            return SchemaInventoryResult.Failure(SharpLinkErrorCode.NotFound);
        entries.Sort(static (left, right) => left.ContractId.CompareTo(right.ContractId));
        return new(default, entries.ToArray(), document);
    }
}
