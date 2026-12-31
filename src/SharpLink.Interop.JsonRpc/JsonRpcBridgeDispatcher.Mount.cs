using SharpLink.Client;

namespace SharpLink.Interop.JsonRpc;

public sealed partial class JsonRpcBridgeDispatcher
{
    private sealed record Publication(byte[] Legacy, byte[] WithEnumMembers, SharpLinkSchemaEntry? Entry,
        string[] Methods, Func<SharpLinkAuthenticationContext?, bool>? Visible = null);

    private sealed class Catalog(Catalog? source = null, Task? changed = null,
        SharpLinkClient? client = null, SharpLinkVersionConnection? connection = null)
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
            => entry is null || Changed is { IsCompleted: false } ||
               (_visible?.Contains(entry) != false && client!.StillAdvertises(connection!, entry));

        internal Route? Resolve(string name)
            => Routes.TryGetValue(name, out var route) && IsCurrent(route.Entry) ? route : null;
    }

    private sealed class Mount(SharpLinkClient client, string[] rules)
    {
        internal SharpLinkClient Client { get; } = client;
        internal CancellationTokenSource Stop { get; } = new();
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task Worker { get; set; } = Task.CompletedTask;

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

    private Mount? _mount;
    private volatile Catalog? _publishedCatalog;

    // Capture once per operation. Routes hold their own channels through completion.
    private Catalog CurrentCatalog => _publishedCatalog ?? _localCatalog;

    /// <summary>
    /// Mounts the selected fully qualified contract names on one connected, caller-owned native client.
    /// A rule ending in <c>.*</c> selects a namespace and its children. Other names are exact and case-sensitive.
    /// </summary>
    /// <remarks>
    /// Call once after local registrations and before serving requests. The token covers initial discovery.
    /// During refresh, only routes with unchanged owners on the original connection remain available.
    /// Use a separate upstream client for canary routing of a mounted contract. A canary
    /// can retain an older declaration while discovery follows the current public owner.
    /// Local routes are never replaced. Dispose this dispatcher before disposing the upstream client.
    /// </remarks>
    public async ValueTask MountSchemasAsync(ISharpLinkClient client, IReadOnlyCollection<string> allowedContracts,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(allowedContracts);
        cancellationToken.ThrowIfCancellationRequested();
        if (client is not SharpLinkClient native)
            throw new NotSupportedException("Schema mounting requires a native SharpLink client.");
        var rules = allowedContracts.Take(513).ToArray();
        if (rules.Length is 0 or > 512 || rules.Any(static rule => !ValidRule(rule)))
            throw new ArgumentException("Specify 1 to 512 contract names or namespace.* rules.", nameof(allowedContracts));

        Mount mount;
        lock (_localCatalog)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            if (_mount is not null) throw new InvalidOperationException("A backend is already mounted.");
            _mount = mount = new Mount(native, rules);
        }
        try
        {
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, mount.Stop.Token);
            var initial = await RefreshAsync(mount, startup.Token).ConfigureAwait(false);
            using var flow = ExecutionContext.IsFlowSuppressed() ? default : ExecutionContext.SuppressFlow();
            mount.Worker = Task.Run(() => WatchAsync(mount, initial.Changed!));
        }
        catch
        {
            lock (_localCatalog)
            {
                if (_disposed == 0)
                {
                    _publishedCatalog = null;
                    _mount = null;
                    mount.Stop.Dispose();
                }
            }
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
            var changed = mount.Client.SchemaCatalogChanged;
            var next = await ReadCatalogAsync(mount, changed, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (changed.IsCompleted) continue;
            _publishedCatalog = next;
            return next;
        }
    }

    private async Task<Catalog> ReadCatalogAsync(Mount mount, Task changed, CancellationToken token)
    {
        var client = mount.Client;
        var connection = client.CaptureSchemaConnection();
        var entries = await client.ListSchemasAsync(connection, token).ConfigureAwait(false);
        _publishedCatalog?.RestrictTo(entries);
        var next = new Catalog(_localCatalog, changed, client, connection);
        var codec = new PayloadCodec(_options.MaxJsonPayloadBytes);
        var remaining = 16 * 1024 * 1024;
        foreach (var entry in entries)
        {
            if (changed.IsCompleted) break;
            if (!mount.Allows(entry.ContractName)) continue;
            var document = await client.GetSchemaAsync(connection, entry.ContractId, token).ConfigureAwait(false);
            if (document.Entry != entry)
                throw new SharpLinkException(SharpLinkErrorCode.FailedPrecondition, "Backend schema identity changed.");
            remaining -= document.Utf8Json.Length;
            if (remaining < 0) throw JsonRpcWire.Limit();
            var schema = SharpLinkSchemaCodec.Decode(document.Utf8Json.Span);
            if (!ValidSegment(schema.ContractName) || !entry.ContractName.Split('.').All(ValidSegment) ||
                schema.Methods.Any(static method => !ValidSegment(method.Name)))
                throw new SharpLinkException(SharpLinkErrorCode.FailedPrecondition, "Invalid backend route name.");
            var channel = SchemaChannelProjection.Create(client, entry, schema, out var descriptors);
            var methods = descriptors.ToDictionary(static item => item.Invocation.MethodId);
            Register(next, entry.ContractName, schema, document.Utf8Json.ToArray(),
                method => Forward(channel, codec, methods[method.MethodId].Invocation), forwarded: true, entry: entry);
        }
        return next;
    }

    private async Task WatchAsync(Mount mount, Task changed)
    {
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
                        // Fail closed on policy or validation failure. Registry churn and
                        // control-slot contention may be retried with the same pinned owners.
                        if (error is not SharpLinkException
                            {
                                Code: SharpLinkErrorCode.ResourceExhausted or
                            SharpLinkErrorCode.Unavailable or SharpLinkErrorCode.NotFound
                            })
                            _publishedCatalog = null;
                        var retry = mount.Client.SchemaCatalogChanged;
                        try { await retry.WaitAsync(TimeSpan.FromMilliseconds(delay), token).ConfigureAwait(false); }
                        catch (TimeoutException) { }
                        delay = Math.Min(delay * 2, 30_000);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private async ValueTask StopMountAsync()
    {
        Mount? mount;
        lock (_localCatalog) mount = _mount;
        if (mount is null) return;
        await mount.Stop.CancelAsync().ConfigureAwait(false);
        await mount.Started.Task.ConfigureAwait(false);
        await mount.Worker.ConfigureAwait(false);
        _publishedCatalog = null;
        _mount = null;
        mount.Stop.Dispose();
    }
}
