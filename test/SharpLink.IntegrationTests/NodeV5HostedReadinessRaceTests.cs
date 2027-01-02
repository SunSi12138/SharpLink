using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using SharpLink.Hosting;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    // Only the health check inherits the callback. A background supervisor
    // sampling the same clock cannot consume the transition under test.
    private sealed class ReadinessClock : TimeProvider
    {
        internal readonly AsyncLocal<Action?> OnSample = new();

        public override DateTimeOffset GetUtcNow()
        {
            OnSample.Value?.Invoke();
            return base.GetUtcNow();
        }
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task CombinedReadinessChecksTheCatalogAfterSamplingTheTargetClock(bool afterProbe, bool stop)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var pipe = "n5-ready-clock-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api").Build();
        await server.StartAsync(ct);
        var clock = new ReadinessClock();
        var probes = 0;
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddSharpLinkNode("client", b => b.DialPipe("hub", pipe).Gateway("local")
                .AllowAnonymous("hub", "local").ConfigureRuntime(r => r.UseTimeProvider(clock)))
            .AddSharpLinkProbeHealthCheck<INodeV5Counter>("client", "combined", "cluster", TimeSpan.FromSeconds(5),
                (_, _) => { Interlocked.Increment(ref probes); return ValueTask.FromResult(true); },
                [("local", typeof(INodeV5Counter))]);
        using var host = builder.Build();
        await host.StartAsync(ct);
        var client = host.Services.GetRequiredService<ISharpLinkNodeAccessor>().GetNode("client");
        var checks = host.Services.GetRequiredService<HealthCheckService>();
        await using var service = await client.CreateServiceAsync<INodeV5Counter>(new Counter(1), Expose.On("local"), ct);
        await using var target = await client.CreateTargetAsync("cluster", new(["hub"]), ct);
        await target.WaitForReadyAsync(Timeout.InfiniteTimeSpan, ct);
        Task? transition = null;
        var triggered = 0;
        clock.OnSample.Value = () =>
        {
            if (afterProbe && Volatile.Read(ref probes) == 0) return;
            if (Interlocked.Exchange(ref triggered, 1) != 0) return;
            transition = stop ? client.StopAsync(TimeSpan.Zero) : service.RemoveServiceAsync(cancellationToken: ct).AsTask();
        };
        try
        {
            var report = await checks.CheckHealthAsync(registration => registration.Name == "combined", ct);
            CheckBlocked(report, "combined", stop ? "node" : "service");
            Check(transition != null && probes == (afterProbe ? 1 : 0), "A stale prerequisite reached the probe.");
            await transition!.WaitAsync(ct);
        }
        finally { clock.OnSample.Value = null; }
        await host.StopAsync(ct);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ProbeCompletionRechecksAuthorizationWithoutAffectingAnotherTarget(bool result)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var pipe = "n5-ready-auth-" + Guid.NewGuid().ToString("N");
        var clock = new ManualTimeProvider();
        var expires = clock.GetUtcNow().AddMinutes(1);
        var verifier = SharpLinkAuthenticator.CreateServer((_, _) => ValueTask.FromResult(
            SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("server", "east", ["read"], expires))));
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe)
            .Authenticate("api", RolloutIdentity("east", "health")).Build();
        await using var service = await server.CreateServiceAsync<INodeV5Counter>(new Counter(2),
            Expose.On("api").AllowHealthProbes("health"), ct);
        await server.StartAsync(ct);
        var completed = 0;
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddSharpLinkNode("client", b => b.DialPipe("short", pipe).Authenticate("short", verifier)
                .DialPipe("long", pipe).Authenticate("long", RolloutIdentity("east", "read"))
                .ConfigureRuntime(r => r.UseTimeProvider(clock)))
            .AddSharpLinkTargetHealthCheck("client", "orders")
            .AddSharpLinkTargetHealthCheck("client", "payments")
            .AddSharpLinkProbeHealthCheck<INodeV5Counter>("client", "probe", "payments", TimeSpan.FromSeconds(5),
                async (proxy, token) =>
                {
                    if (await proxy.Add(40, token) != 42) return false;
                    Interlocked.Increment(ref completed);
                    // Expire only the credential. Neither the monotonic probe
                    // budget nor the session cleanup timer has advanced.
                    clock.SetUtcNow(expires);
                    return result;
                });
        using var host = builder.Build();
        await host.StartAsync(ct);
        var client = host.Services.GetRequiredService<ISharpLinkNodeAccessor>().GetNode("client");
        var checks = host.Services.GetRequiredService<HealthCheckService>();
        var options = new NodeTargetOptions(["short"]) { RequiredScope = "read", RequiredContracts = [typeof(INodeV5Counter)] };
        await using var payments = await client.CreateTargetAsync("payments", options, ct);
        await using var orders = await client.CreateTargetAsync("orders", options with { Endpoints = ["long"] }, ct);
        await Task.WhenAll(payments.WaitForReadyAsync(Timeout.InfiniteTimeSpan, ct),
            orders.WaitForReadyAsync(Timeout.InfiniteTimeSpan, ct));
        CheckBlocked(await checks.CheckHealthAsync(r => r.Name == "probe", ct), "probe", "target");
        var report = await checks.CheckHealthAsync(ct);
        CheckBlocked(report, "sharplink_target:client:payments", "target");
        CheckBlocked(report, "probe", "target");
        Check(completed == 1 && payments.Statistics.Selections == 1 && orders.Statistics.Selections == 0 &&
            report.Entries["sharplink_target:client:orders"].Status == HealthStatus.Healthy &&
            report.Entries["sharplink_node:client"].Status == HealthStatus.Healthy,
            "An expired credential reached a second probe, fell back to another target or changed unrelated health.");
        await host.StopAsync(ct);
    }

    [Test]
    public async Task RebindingARequiredContractDoesNotRestoreWithdrawnProbePermission()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var pipe = "n5-ready-grant-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe)
            .Authenticate("api", RolloutIdentity("east", "read", "health")).Build();
        var ordinary = Expose.On("api").RequireScope("read");
        await using var service = await server.CreateServiceAsync<INodeV5Counter>(new Counter(2),
            ordinary.AllowHealthProbes("health"), ct);
        await server.StartAsync(ct);
        var probes = 0;
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddSharpLinkNode("client", b => b.DialPipe("hub", pipe).AllowAnonymous("hub"))
            .AddSharpLinkTargetHealthCheck("client", "cluster")
            .AddSharpLinkProbeHealthCheck<INodeV5Counter>("client", "probe", "cluster", TimeSpan.FromSeconds(5),
                async (proxy, token) =>
                {
                    Interlocked.Increment(ref probes);
                    return await proxy.Add(40, token) == 42;
                });
        using var host = builder.Build();
        await host.StartAsync(ct);
        var client = host.Services.GetRequiredService<ISharpLinkNodeAccessor>().GetNode("client");
        var checks = host.Services.GetRequiredService<HealthCheckService>();
        await using var target = await client.CreateTargetAsync("cluster", new(["hub"])
        { RequiredContracts = [typeof(INodeV5Counter)] }, ct);
        await target.WaitForReadyAsync(Timeout.InfiniteTimeSpan, ct);
        Check((await checks.CheckHealthAsync(ct)).Status == HealthStatus.Healthy && probes == 1,
            "The original grant did not allow an authenticated probe.");

        var invalidated = target.Current.SelectSessions().Single().SchemaCatalogChanged;
        await service.RemoveServiceAsync(cancellationToken: ct);
        await invalidated.WaitAsync(ct);
        var report = await checks.CheckHealthAsync(ct);
        CheckBlocked(report, "probe", "target");
        CheckBlocked(report, "sharplink_target:client:cluster", "target");
        Check(probes == 1, "A retired required binding reached the business probe.");

        var calls = 0;
        var replacement = new Counter(2)
        {
            Nested = (value, _) =>
            {
                Interlocked.Increment(ref calls);
                return ValueTask.FromResult(value);
            }
        };
        await using var current = await server.CreateServiceAsync<INodeV5Counter>(replacement, ordinary, ct);
        await target.WaitForReadyAsync(Timeout.InfiniteTimeSpan, ct);
        report = await checks.CheckHealthAsync(ct);
        CheckBlocked(report, "probe", "probe");
        Check(report.Entries["sharplink_target:client:cluster"].Status == HealthStatus.Healthy &&
            probes == 2 && calls == 0 && await target.GetProxy<INodeV5Counter>().Add(40, ct) == 42 && calls == 1,
            "Rebinding retained probe permission or lost ordinary method access.");
        await host.StopAsync(ct);
    }
}
