using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using SharpLink.Sdk;

namespace SharpLink.Hosting;

/// <summary>Resolves fully started local nodes by their ordinal registration name.</summary>
public interface ISharpLinkNodeAccessor
{
    /// <summary>Gets a running node, rejecting unknown names and incomplete startup.</summary>
    SharpLinkNode GetNode(string name);
    /// <summary>Tries to obtain a running node without waiting for a network target.</summary>
    bool TryGetNode(string name, [NotNullWhen(true)] out SharpLinkNode? node);
}

public static partial class HostExtensions
{
    /// <summary>Adds a named node or extends the configuration of an existing registration.</summary>
    public static IServiceCollection AddSharpLinkNode(this IServiceCollection services, string name,
        Action<SharpLinkNodeBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        Definition(services, name).Configure.Add(configure);
        return services;
    }

    /// <summary>
    /// Publishes a generated contract when its node starts. A DI registration for the implementation
    /// retains ownership. Otherwise the service generation owns the object constructed by the activator.
    /// </summary>
    public static IServiceCollection AddSharpLinkService<TContract,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TImplementation>(
        this IServiceCollection services, string name, Expose expose, RpcLifetime lifetime = RpcLifetime.Singleton)
        where TContract : class, IService where TImplementation : class, TContract
    {
        ArgumentNullException.ThrowIfNull(expose);
        var plan = Definition(services, name);
        if (plan.Publish.ContainsKey(typeof(TContract))) throw new InvalidOperationException($"Duplicate service for node '{name}'.");
        plan.Publish.Add(typeof(TContract), async (node, root, token) =>
        {
            var registered = root.GetService<IServiceProviderIsService>()?.IsService(typeof(TImplementation)) == true;
            if (registered)
            {
                var registration = new RpcService<TContract>(node, expose);
                node.Change(registration, 0, () => node.Single<TContract>(
                    provider => provider.GetRequiredService<TImplementation>(), lifetime, owned: false), token);
            }
            else
            {
                _ = await node.CreateServiceAsync<TContract>(provider => ActivatorUtilities.CreateInstance<TImplementation>(provider),
                    lifetime, expose, token).ConfigureAwait(false);
            }
        });
        return services;
    }

    /// <summary>Adds a separate remote readiness check for one named target.</summary>
    public static IServiceCollection AddSharpLinkTargetHealthCheck(this IServiceCollection services, string name, string target)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(target);
        _ = Definition(services, name);
        AddNodeHealth(services, name, target);
        return services;
    }

    private static NodeDefinition Definition(IServiceCollection services, string name)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var definition = services.Where(x => x.ServiceType == typeof(NodeDefinition) && !x.IsKeyedService)
            .Select(x => x.ImplementationInstance).OfType<NodeDefinition>().SingleOrDefault(x => x.Name == name);
        if (definition != null) return definition;

        if (services.Any(x => x.ServiceType == typeof(SharpLinkNode) && Equals(x.ServiceKey, name)))
            throw new InvalidOperationException($"Duplicate node registration for '{name}'.");
        definition = new(name);
        services.AddSingleton(definition);
        services.AddKeyedSingleton<NodeSlot>(name, (_, _) => new());
        services.AddKeyedSingleton<SharpLinkNode>(name, (provider, _) =>
        {
            var builder = SharpLinkNode.CreateBuilder().UseServiceProvider(provider);
            if (definition.Configure.Count == 0) throw new InvalidOperationException($"Missing configuration for node '{name}'.");
            foreach (var configure in definition.Configure) configure(builder);
            var slot = provider.GetRequiredKeyedService<NodeSlot>(name);
            return slot.Created = builder.Build();
        });
        services.TryAddSingleton<NodeHost>();
        services.TryAddSingleton<ISharpLinkNodeAccessor>(sp => sp.GetRequiredService<NodeHost>());
        services.AddHostedService<NodeHost>(sp => sp.GetRequiredService<NodeHost>());
        AddNodeHealth(services, name, null);
        return definition;
    }

    private static void AddNodeHealth(IServiceCollection services, string name, string? target)
    {
        var checkName = target == null ? $"sharplink_node:{name}" : $"sharplink_target:{name}:{target}";
        services.AddHealthChecks().Add(new HealthCheckRegistration(checkName,
            provider => new NodeHealth(provider.GetRequiredService<ISharpLinkNodeAccessor>(), name, target),
            HealthStatus.Unhealthy, [target == null ? "live" : "ready"]));
    }

    private sealed class NodeHealth(ISharpLinkNodeAccessor accessor, string name, string? target) : IHealthCheck
    {
        public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!accessor.TryGetNode(name, out var node))
                return Task.FromResult(HealthCheckResult.Unhealthy("Node is not running."));
            if (target != null && (!node.TryGetTarget(target, out var selected) || !selected.Status.IsReady))
                return Task.FromResult(HealthCheckResult.Unhealthy("Required target sessions are not ready."));
            return Task.FromResult(HealthCheckResult.Healthy());
        }
    }

    // A later keyed DI registration can shadow our factory. Only take ownership
    // of the instance built by this provider for this exact name.
    private sealed class NodeSlot
    {
        private readonly TaskCompletionSource<SharpLinkNode?> _acquired = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task<SharpLinkNode?> Acquired => _acquired.Task;
        internal SharpLinkNode? Created;

        internal SharpLinkNode Acquire(IServiceProvider provider, string name)
        {
            try
            {
                var node = provider.GetRequiredKeyedService<SharpLinkNode>(name);
                if (!ReferenceEquals(Created, node))
                    throw new InvalidOperationException($"Conflicting node registration for '{name}'.");
                return node;
            }
            finally { _acquired.SetResult(Created); }
        }
    }

    private sealed class NodeDefinition(string name)
    {
        internal string Name { get; } = name;
        internal List<Action<SharpLinkNodeBuilder>> Configure { get; } = [];
        internal Dictionary<Type, Func<SharpLinkNode, IServiceProvider, CancellationToken, ValueTask>> Publish { get; } = [];
    }

    private sealed class NodeHost(IServiceProvider provider, IEnumerable<NodeDefinition> definitions)
        : IHostedService, ISharpLinkNodeAccessor
    {
        private readonly ConcurrentDictionary<string, SharpLinkNode> _running = new(StringComparer.Ordinal);
        private readonly List<Task<SharpLinkNode?>> _owned = [];
        private readonly Lock _gate = new();
        private Task? _startup;
        private Task<List<Exception>>? _cleanup;

        public SharpLinkNode GetNode(string name) => TryGetNode(name, out var node) ? node :
            throw new InvalidOperationException($"Node '{name}' is not running.");

        public bool TryGetNode(string name, [NotNullWhen(true)] out SharpLinkNode? node)
        {
            if (_running.TryGetValue(name, out node) && node.State == NodeState.Running) return true;
            node = null;
            return false;
        }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested) return Task.FromCanceled(cancellationToken);
            lock (_gate)
            {
                // A cleanup callback must never join the startup waiting for it.
                // After rollback, replay the original failure to later observers.
                if (_cleanup != null && _startup?.IsFaulted != true)
                    return Task.FromException(new InvalidOperationException("Host shutdown already started."));
                if (_startup != null) return _startup.WaitAsync(cancellationToken);
                // Publish the shared attempt before user configuration can reenter the host.
                return _startup = Task.Run(() => StartCoreAsync(cancellationToken));
            }
        }

        private async Task StartCoreAsync(CancellationToken cancellationToken)
        {
            try
            {
                foreach (var plan in definitions)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    // Reserve ownership before DI invokes application code. Shutdown can
                    // drain earlier nodes immediately and still join this resolution.
                    var slot = provider.GetRequiredKeyedService<NodeSlot>(plan.Name);
                    lock (_gate)
                    {
                        if (_cleanup != null) throw new InvalidOperationException("Host shutdown already started.");
                        _owned.Add(slot.Acquired);
                    }
                    var node = slot.Acquire(provider, plan.Name);
                    lock (_gate)
                        if (_cleanup != null) throw new InvalidOperationException("Host shutdown interrupted startup.");
                    foreach (var publish in plan.Publish.Values)
                        await publish(node, provider, cancellationToken).ConfigureAwait(false);
                    await node.StartAsync(cancellationToken).ConfigureAwait(false);
                    lock (_gate)
                    {
                        if (_cleanup != null) throw new InvalidOperationException("Host shutdown interrupted startup.");
                        _running[plan.Name] = node;
                    }
                }
            }
            catch (Exception error)
            {
                var failures = await BeginRelease(rollback: true, default).ConfigureAwait(false);
                if (failures.Count > 0) throw new AggregateException(new[] { error }.Concat(failures));
                throw;
            }
        }

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            // Host cancellation bounds the whole wait, including DisposeAsync. A later
            // observer can join the same cleanup and recover any release failures.
            var failures = await BeginRelease(rollback: false, cancellationToken).WaitAsync(cancellationToken).ConfigureAwait(false);
            if (failures.Count > 0) throw new AggregateException(failures);
        }

        private Task<List<Exception>> BeginRelease(bool rollback, CancellationToken deadline)
        {
            lock (_gate)
            {
                _running.Clear();
                return _cleanup ??= ReleaseAsync(rollback, deadline);
            }
        }

        private async Task<List<Exception>> ReleaseAsync(bool rollback, CancellationToken deadline)
        {
            var failures = new List<Exception>();
            // During failed startup an earlier node may still be needed by
            // the next node's cleanup. Normal shutdown closes all admissions
            // together and shares the host's remaining grace period.
            if (!rollback)
            {
                var combined = Task.WhenAll(_owned.Select(async acquired =>
                {
                    if (await acquired.ConfigureAwait(false) is { } node)
                        await node.StopHostedAsync(deadline).ConfigureAwait(false);
                }));
                try { await combined.ConfigureAwait(false); }
                catch (Exception error)
                {
                    if (combined.Exception != null) failures.AddRange(combined.Exception.InnerExceptions);
                    else failures.Add(error);
                }
            }
            for (var i = _owned.Count - 1; i >= 0; --i)
                try
                {
                    if (await _owned[i].ConfigureAwait(false) is { } node)
                        await node.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception error) { if (!failures.Contains(error)) failures.Add(error); }
            _owned.Clear();
            return failures;
        }
    }
}
