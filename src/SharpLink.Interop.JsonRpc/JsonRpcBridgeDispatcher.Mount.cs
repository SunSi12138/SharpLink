using SharpLink.Client;

namespace SharpLink.Interop.JsonRpc;

public sealed partial class JsonRpcBridgeDispatcher
{
    private sealed record Publication(byte[] Legacy, byte[] WithEnumMembers, SharpLinkSchemaEntry? Entry,
        string[] Methods, Func<SharpLinkAuthenticationContext?, HashSet<long>>? Permitted = null);

    private sealed class Catalog(Catalog? source = null, Task? changed = null,
        SharpLinkClient? client = null, SharpLinkVersionConnection? connection = null, PeerSession? session = null)
    {
        internal Task? Changed { get; } = changed;
        internal Dictionary<string, Route> Routes { get; } = source is null
            ? new(StringComparer.Ordinal) : new(source.Routes, StringComparer.Ordinal);
        internal Dictionary<string, Publication> Schemas { get; } = source is null
            ? new(StringComparer.Ordinal) : new(source.Schemas, StringComparer.Ordinal);

        // A new list can revoke visibility even for the same wire identity. Intersect
        // it with the old publication before downloading any individual documents.
        private volatile HashSet<SharpLinkSchemaEntry>? _visible;

        internal void RestrictTo(IReadOnlyList<SharpLinkSchemaEntry> entries)
        {
            var visible = entries.ToHashSet();
            if (_visible is { } previous) visible.IntersectWith(previous);
            _visible = visible;
        }

        internal bool IsCurrent(SharpLinkSchemaEntry? entry)
            => entry is null || (session is not null
                ? session.IsActive && Changed is { IsCompleted: false }
                : Changed is { IsCompleted: false } ||
                  _visible?.Contains(entry) != false && client!.StillAdvertises(connection!, entry));

        internal Route? Resolve(string name)
            => Routes.TryGetValue(name, out var route) && IsCurrent(route.Entry) ? route : null;
    }

    private sealed class Mount(SharpLinkClient? client, PeerSession? session, string[] rules)
    {
        internal SharpLinkClient? Client { get; } = client;
        internal PeerSession? Session { get; } = session;
        internal Task Changed => Session?.SchemaCatalogChanged ?? Client!.SchemaCatalogChanged;
        internal CancellationTokenSource Stop { get; } = new();
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task Worker { get; set; } = Task.CompletedTask;
        internal volatile Catalog? Published;

        internal bool Allows(string name)
        {
            foreach (var rule in rules)
            {
                if (rule.EndsWith('*') ? name.AsSpan().StartsWith(rule.AsSpan(0, rule.Length - 1), StringComparison.Ordinal)
                    : rule == name)
                    return true;
            }
            return false;
        }
    }

    private volatile Mount? _mount;

    // Each watcher can publish only to its own mount. A previously captured route
    // retains its channel and cannot be redirected by a later explicit mount.
    private Catalog CurrentCatalog => _mount?.Published ?? _localCatalog;

    /// <summary>
    /// Mounts exact contract names or namespace.* rules discovered on one caller-owned session.
    /// Register local services before mounting. The token covers initial discovery only.
    /// </summary>
    /// <remarks>
    /// An invalidated catalogue is hidden until the replacement has been authorized and validated.
    /// Active calls keep their selected channel. Disconnecting the session removes all mounted routes
    /// and allows a new session to be mounted explicitly.
    /// </remarks>
    public ValueTask MountSchemasAsync(PeerSession session, IReadOnlyCollection<string> allowedContracts,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        return MountAsync(null, session, allowedContracts, cancellationToken);
    }

    // Isolated contract-version tests still exercise the previous connection implementation.
    internal ValueTask MountSchemasAsync(ISharpLinkClient client, IReadOnlyCollection<string> allowedContracts,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        if (client is not SharpLinkClient native)
            throw new NotSupportedException("Schema mounting requires a native SharpLink client.");
        return MountAsync(native, null, allowedContracts, cancellationToken);
    }

    private async ValueTask MountAsync(SharpLinkClient? native, PeerSession? session,
        IReadOnlyCollection<string> allowedContracts, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(allowedContracts);
        cancellationToken.ThrowIfCancellationRequested();
        var rules = allowedContracts.Take(513).ToArray();
        if (rules.Length is 0 or > 512 || rules.Any(static rule => !ValidRule(rule)))
            throw new ArgumentException("Specify 1 to 512 contract names or namespace.* rules.", nameof(allowedContracts));

        Mount mount;
        Mount? previous;
        lock (_localCatalog)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            previous = _mount;
            if (previous is not null && previous.Session is not { IsActive: false })
                throw new InvalidOperationException("A backend is already mounted.");
            _mount = mount = new Mount(native, session, rules);
        }
        try
        {
            // Disconnect can precede the old watcher's continuation. Claim cleanup
            // in the same critical section as the replacement and join outside it.
            if (previous is not null) await StopDetachedMountAsync(previous).ConfigureAwait(false);
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, mount.Stop.Token);
            var initial = await RefreshAsync(mount, startup.Token).ConfigureAwait(false);
            using var flow = ExecutionContext.IsFlowSuppressed() ? default : ExecutionContext.SuppressFlow();
            mount.Worker = Task.Run(() => WatchAsync(mount, initial.Changed!));
        }
        catch
        {
            RetireMount(mount);
            throw;
        }
        finally { mount.Started.TrySetResult(); }
    }

    private static bool ValidRule(string? rule)
    {
        if (string.IsNullOrWhiteSpace(rule)) return false;
        var name = rule.EndsWith(".*", StringComparison.Ordinal) ? rule[..^2] : rule;
        return name.Split('.').All(ValidSegment);
    }

    private static bool ValidSegment(string part)
        => part.Length > 0 && part.All(static c => c is not ('*' or '.' or '/' or '\\') &&
            !char.IsWhiteSpace(c) && !char.IsControl(c));

    private async Task<Catalog> RefreshAsync(Mount mount, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (mount.Session is { IsActive: false })
                throw new SharpLinkException(SharpLinkErrorCode.Unavailable, "The upstream session has closed.");
            var changed = mount.Changed;
            var next = await ReadCatalogAsync(mount, changed, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (changed.IsCompleted) continue;
            mount.Published = next;
            return next;
        }
    }

    private async Task<Catalog> ReadCatalogAsync(Mount mount, Task changed, CancellationToken token)
    {
        var client = mount.Client;
        var session = mount.Session;
        var connection = client?.CaptureSchemaConnection();
        var entries = session is not null
            ? await session.ListSchemasAsync(token).ConfigureAwait(false)
            : await client!.ListSchemasAsync(connection!, token).ConfigureAwait(false);
        mount.Published?.RestrictTo(entries);
        var next = new Catalog(_localCatalog, changed, client, connection, session);
        var codec = new PayloadCodec(_options.MaxJsonPayloadBytes);
        var remaining = 16 * 1024 * 1024;
        foreach (var entry in entries)
        {
            if (changed.IsCompleted) break;
            if (!mount.Allows(entry.ContractName)) continue;
            var document = session is not null
                ? await session.GetSchemaAsync(entry.ContractId, token).ConfigureAwait(false)
                : await client!.GetSchemaAsync(connection!, entry.ContractId, token).ConfigureAwait(false);
            if (document.Entry != entry)
                throw new SharpLinkException(SharpLinkErrorCode.FailedPrecondition, "Backend schema identity changed.");
            remaining -= document.Utf8Json.Length;
            if (remaining < 0) throw JsonRpcWire.Limit();
            var schema = SharpLinkSchemaCodec.Decode(document.Utf8Json.Span);
            if (!ValidSegment(schema.ContractName) || !entry.ContractName.Split('.').All(ValidSegment) ||
                schema.Methods.Any(static method => !ValidSegment(method.Name)))
                throw new SharpLinkException(SharpLinkErrorCode.FailedPrecondition, "Invalid backend route name.");
            if (entry.AssemblyHash != schema.AssemblyHash)
                throw new SharpLinkException(SharpLinkErrorCode.FailedPrecondition, "Backend schema owner changed.");
            SchemaChannelProjection.RequireBindings(schema);
            var descriptors = SchemaChannelProjection.Project(entry, schema);
            var channel = session is not null
                ? session.CreateSchemaChannel(entry, Array.AsReadOnly(descriptors))
                : client!.CreateSchemaChannel(entry.ContractName, entry.ContractId, entry.AssemblyHash, descriptors);
            var methods = descriptors.ToDictionary(static item => item.Invocation.MethodId);
            Register(next, entry.ContractName, schema, document.Utf8Json.ToArray(),
                method => Forward(channel, codec, methods[method.MethodId].Invocation, schema, method.ResponseTypeIndex),
                forwarded: true, entry: entry);
        }
        return next;
    }

    private async Task WatchAsync(Mount mount, Task changed)
    {
        await mount.Started.Task.ConfigureAwait(false);
        var token = mount.Stop.Token;
        try
        {
            while (true)
            {
                await changed.WaitAsync(token).ConfigureAwait(false);
                var delay = 250;
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        changed = (await RefreshAsync(mount, token).ConfigureAwait(false)).Changed!;
                        break;
                    }
                    catch (Exception error) when (error is not OutOfMemoryException and not StackOverflowException)
                    {
                        if (mount.Session is { IsActive: false }) return;
                        // Fail closed on policy or validation failure. Registry churn and
                        // control-slot contention may be retried with the same pinned owners.
                        if (error is not SharpLinkException
                            {
                                Code: SharpLinkErrorCode.ResourceExhausted or
                            SharpLinkErrorCode.Unavailable or SharpLinkErrorCode.NotFound
                            })
                            mount.Published = null;
                        var retry = mount.Changed;
                        try { await retry.WaitAsync(TimeSpan.FromMilliseconds(delay), token).ConfigureAwait(false); }
                        catch (TimeoutException) { }
                        delay = Math.Min(delay * 2, 30_000);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally { RetireMount(mount); }
    }

    // Exactly one owner detaches a mount. A stopped or replaced watcher cannot
    // unpublish its successor or dispose a token source still being cancelled.
    private void RetireMount(Mount mount)
    {
        lock (_localCatalog)
        {
            if (!ReferenceEquals(_mount, mount)) return;
            _mount = null;
        }
        mount.Stop.Dispose();
    }

    private async ValueTask StopMountAsync()
    {
        Mount? mount;
        lock (_localCatalog)
        {
            mount = _mount;
            _mount = null;
        }
        if (mount is not null) await StopDetachedMountAsync(mount).ConfigureAwait(false);
    }

    private static async ValueTask StopDetachedMountAsync(Mount mount)
    {
        try
        {
            await Task.WhenAll(mount.Stop.CancelAsync(), JoinAsync()).ConfigureAwait(false);
        }
        finally { mount.Stop.Dispose(); }

        async Task JoinAsync()
        {
            await mount.Started.Task.ConfigureAwait(false);
            await mount.Worker.ConfigureAwait(false);
        }
    }
}
