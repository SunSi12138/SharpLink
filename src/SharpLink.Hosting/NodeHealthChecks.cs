using System.Collections.Generic;
using System.Linq;
using SharpLink.Sdk;

namespace SharpLink.Hosting;

public static partial class HostExtensions
{
    /// <summary>Registers a named readiness check for local entries and optionally a remote target.
    /// A null contract requires only an open inbound entry. Otherwise that contract must be
    /// published on the specified entry. Unhealthy reports identify the first blocking stage in Data["stage"].</summary>
    public static IServiceCollection AddSharpLinkReadinessCheck(this IServiceCollection services, string name,
        string checkName, IReadOnlyList<(string Endpoint, Type? Contract)>? local = null, string? target = null)
        => AddReadiness(services, name, checkName, local, target, null);

    /// <summary>After local and target readiness, invokes a business probe with a dedicated deadline.
    /// The publisher must authorize the caller with Expose.AllowHealthProbes. Use the supplied
    /// proxy and token during this check only. The timeout must be positive and at most one day.</summary>
    public static IServiceCollection AddSharpLinkProbeHealthCheck<TContract>(this IServiceCollection services,
        string name, string checkName, string target, TimeSpan timeout,
        Func<TContract, CancellationToken, ValueTask<bool>> probe,
        IReadOnlyList<(string Endpoint, Type? Contract)>? local = null) where TContract : class, IService
    {
        ArgumentNullException.ThrowIfNull(probe);
        ArgumentException.ThrowIfNullOrWhiteSpace(target);
        if (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromDays(1))
            throw new ArgumentOutOfRangeException(nameof(timeout));
        return AddReadiness(services, name, checkName, local, target,
            (node, selected, token) => node.ProbeAsync(selected, timeout, probe, token));
    }

    private delegate Task<NodeHealthStage> Probe(SharpLinkNode node, RpcTarget target, CancellationToken token);

    private static IServiceCollection AddReadiness(IServiceCollection services, string name, string checkName,
        IReadOnlyList<(string Endpoint, Type? Contract)>? local, string? target, Probe? probe)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(checkName);
        if (target != null) ArgumentException.ThrowIfNullOrWhiteSpace(target);
        var requirements = local?.ToArray() ?? [];
        foreach (var (endpoint, contract) in requirements)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(endpoint);
            if (contract != null && !typeof(IService).IsAssignableFrom(contract))
                throw new ArgumentException("A required contract must implement IService.", nameof(local));
        }
        _ = Definition(services, name);
        AddNodeHealth(services, name, target, checkName, requirements, probe);
        return services;
    }

    private static void AddNodeHealth(IServiceCollection services, string name, string? target,
        string? checkName = null, (string Endpoint, Type? Contract)[]? local = null, Probe? probe = null)
    {
        var live = target == null && checkName == null;
        checkName ??= live ? $"sharplink_node:{name}" : $"sharplink_target:{name}:{target}";
        services.AddHealthChecks().Add(new HealthCheckRegistration(checkName,
            provider => new NodeHealth(provider.GetRequiredService<ISharpLinkNodeAccessor>(), name, local ?? [], target, probe),
            HealthStatus.Unhealthy, [live ? "live" : "ready"]));
    }

    private sealed class NodeHealth(ISharpLinkNodeAccessor accessor, string name,
        (string Endpoint, Type? Contract)[] local, string? target, Probe? probe) : IHealthCheck
    {
        public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!accessor.TryGetNode(name, out var node)) return Blocked(NodeHealthStage.Node);
            var stage = node.CheckReadiness(local, target, out var selected, out var revision);
            if (stage == NodeHealthStage.Ready && probe != null && selected != null)
            {
                var result = await probe(node, selected, cancellationToken).ConfigureAwait(false);
                // Recheck the prerequisites in order, including when the probe
                // failed because a prerequisite disappeared while it ran.
                if (!accessor.TryGetNode(name, out var running) || running != node) return Blocked(NodeHealthStage.Node);
                stage = node.CheckReadiness(local, target, out var current, out var currentRevision);
                if (stage == NodeHealthStage.Ready)
                    stage = current == selected && currentRevision == revision ? result : NodeHealthStage.Target;
            }
            return stage == NodeHealthStage.Ready ? HealthCheckResult.Healthy() : Blocked(stage);
        }

        private static HealthCheckResult Blocked(NodeHealthStage stage)
        {
            var (key, description) = stage switch
            {
                NodeHealthStage.Node => ("node", "Node is not running."),
                NodeHealthStage.Endpoint => ("endpoint", "Required local entry is not open."),
                NodeHealthStage.Service => ("service", "Required local service is not published on its entry."),
                NodeHealthStage.Target => ("target", "Required target sessions are not ready."),
                NodeHealthStage.Probe => ("probe", "Business probe failed."),
                NodeHealthStage.ProbeTimeout => ("probe_timeout", "Business probe timed out."),
                _ => throw new ArgumentOutOfRangeException(nameof(stage))
            };
            return HealthCheckResult.Unhealthy(description, data: new Dictionary<string, object> { ["stage"] = key });
        }
    }
}
