using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using SharpLink.Hosting;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    private static void CheckBlocked(HealthReport health, string check, string stage)
    {
        var entry = health.Entries[check];
        Check(entry.Status == HealthStatus.Unhealthy && entry.Exception == null &&
            entry.Data.TryGetValue("stage", out var value) && Equals(value, stage),
            $"Expected '{check}' to be blocked at '{stage}', got '{entry.Description}'.");
    }

    [Test]
    public async Task HostedReadinessRequiresOpenEntriesAndCurrentLocalPublications()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var pipe = "n5-health-local-" + Guid.NewGuid().ToString("N");
        var builder = Host.CreateApplicationBuilder();
        (string Endpoint, Type? Contract)[] local = [("api", typeof(INodeV5Counter)), ("web", null)];
        var probes = 0;
        builder.Services.AddSharpLinkNode("local", b => b.ListenPipe("api", pipe).Gateway("web")
                .ListenPipe("out", pipe + "-out").AllowAnonymous("api", "web", "out").OutboundOnly("out"))
            .AddSharpLinkReadinessCheck("local", "unknown", [("missing", null)])
            .AddSharpLinkReadinessCheck("local", "outbound", [("out", null)])
            .AddSharpLinkReadinessCheck("local", "local-ready", local)
            .AddSharpLinkProbeHealthCheck<INodeV5Counter>("local", "combined", "remote", TimeSpan.FromSeconds(1),
                (_, _) => { ++probes; return ValueTask.FromResult(true); }, local);
        local[0] = ("missing", null);
        using var host = builder.Build();
        var checks = host.Services.GetRequiredService<HealthCheckService>();
        CheckBlocked(await checks.CheckHealthAsync(ct), "local-ready", "node");
        await host.StartAsync(ct);
        var node = host.Services.GetRequiredService<ISharpLinkNodeAccessor>().GetNode("local");
        var health = await checks.CheckHealthAsync(ct);
        Check(health.Entries["sharplink_node:local"].Status == HealthStatus.Healthy, "Readiness changed liveness.");
        CheckBlocked(health, "unknown", "endpoint");
        CheckBlocked(health, "outbound", "endpoint");
        CheckBlocked(health, "local-ready", "service");
        await using (var other = await node.CreateServiceAsync<INodeV5Counter>(new Counter(0), Expose.On("web"), ct))
            CheckBlocked(await checks.CheckHealthAsync(ct), "local-ready", "service");
        var activated = 0;
        await using (var api = await node.CreateServiceAsync<INodeV5Counter>(_ => new Counter(++activated),
            RpcLifetime.Call, Expose.On("api"), ct))
        {
            health = await checks.CheckHealthAsync(ct);
            Check(health.Entries["local-ready"].Status == HealthStatus.Healthy && activated == 0,
                "Readiness changed with the caller's configuration array or activated the service.");
            CheckBlocked(health, "combined", "target");
        }
        CheckBlocked(await checks.CheckHealthAsync(ct), "combined", "service");
        Check(probes == 0, "The business probe ran before its prerequisites were ready.");
        await host.StopAsync(ct);
        CheckBlocked(await checks.CheckHealthAsync(ct), "local-ready", "node");
    }

    [Test]
    public async Task CallbackReadinessCannotOutliveStopDuringTheClockSample()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var clock = new AdmissionReentryClock();
        var wire = new RecoveryWire();
        var verifier = SharpLinkAuthenticator.CreateServer((_, _) => ValueTask.FromResult(
            SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("peer", expiresAt: DateTimeOffset.MaxValue))));
        await using var server = SharpLinkNode.CreateBuilder()
            .Listen("api", _ => ValueTask.FromResult<IServerTransportListener>(wire))
            .AllowAnonymous("api")
            .OnPeerConnected(peer => { wire.Accepted.Writer.TryWrite(peer); return default; }).Build();
        var dialer = new RecoveryDialer(wire);
        await using var client = SharpLinkNode.CreateBuilder().Dial("hub", () => dialer).Authenticate("hub", verifier)
            .ConfigureRuntime(runtime => runtime.UseTimeProvider(clock)).Build();
        await Task.WhenAll(client.StartAsync(ct), server.StartAsync(ct));
        await using var session = await client.ConnectAsync("hub", ct);
        await using var incoming = await wire.Accepted.Reader.ReadAsync(ct);
        Check(client.CheckLocalHealth([("hub", null)]) == NodeHealthStage.Ready,
            "The authenticated callback entry was not ready.");
        Task? stopping = null;
        clock.OnUtcNow = () => stopping = client.StopAsync(TimeSpan.Zero);
        Check(client.CheckLocalHealth([("hub", null)]) == NodeHealthStage.Node && stopping != null,
            "A callback session certified readiness while its clock stopped the node.");
        await stopping!.WaitAsync(ct);
        await dialer.CheckDisconnectAsync(client, session, server, incoming, ct);
    }

    [Test]
    public async Task HostedReadinessStopsBeforeProbingATargetWithExpiredAuthorization()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var pipe = "n5-health-expiry-" + Guid.NewGuid().ToString("N");
        var clock = new ManualTimeProvider();
        var identity = new SharpLinkAuthenticationContext("payments", "tenant", ["read"], clock.GetUtcNow().AddMinutes(1));
        var verifier = SharpLinkAuthenticator.CreateServer((_, _) =>
            ValueTask.FromResult(SharpLinkAuthenticationResult.Authenticate(identity)));
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api").Build();
        await using var service = await server.CreateServiceAsync<INodeV5Counter>(new Counter(1), Expose.On("api"), ct);
        await server.StartAsync(ct);
        var builder = Host.CreateApplicationBuilder();
        var probes = 0;
        builder.Services.AddSharpLinkNode("client", b => b.DialPipe("hub", pipe).Authenticate("hub", verifier)
                .ConfigureRuntime(r => r.UseTimeProvider(clock)))
            .AddSharpLinkTargetHealthCheck("client", "cluster")
            .AddSharpLinkProbeHealthCheck<INodeV5Counter>("client", "combined", "cluster", TimeSpan.FromSeconds(1),
                (_, _) => { ++probes; return ValueTask.FromResult(true); });
        using var host = builder.Build();
        await host.StartAsync(ct);
        var client = host.Services.GetRequiredService<ISharpLinkNodeAccessor>().GetNode("client");
        var checks = host.Services.GetRequiredService<HealthCheckService>();
        await using var target = await client.CreateTargetAsync("cluster", new(["hub"])
        {
            RequiredScope = "read",
            RequiredContracts = [typeof(INodeV5Counter)]
        }, ct);
        await target.WaitForReadyAsync(Timeout.InfiniteTimeSpan, ct);
        Check((await checks.CheckHealthAsync(ct)).Status == HealthStatus.Healthy && probes == 1,
            "The qualified session did not pass readiness.");
        clock.Advance(TimeSpan.FromMinutes(1));
        var health = await checks.CheckHealthAsync(ct);
        CheckBlocked(health, "combined", "target");
        CheckBlocked(health, "sharplink_target:client:cluster", "target");
        Check(probes == 1 && health.Entries["sharplink_node:client"].Status == HealthStatus.Healthy,
            "Expired authorization reached the probe or changed liveness.");
        await host.StopAsync(ct);
    }

    [Test]
    public async Task HostedBusinessProbesRequirePermissionAndNeverChangeCandidateSamples()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var pipe = "n5-health-probe-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("monitor", pipe).ListenPipe("ordinary", pipe + "-app")
            .Authenticate("monitor", RolloutIdentity("tenant", "read", "health"))
            .Authenticate("ordinary", RolloutIdentity("tenant", "read")).Build();
        var exposure = Expose.On("monitor", "ordinary").AllowHealthProbes("health")
            .RequireScope("read").RequireMethodScope("Add", "read").AllowGenerationSelection("route");
        await using var service = await server.CreateServiceAsync<INodeV5Counter>(new Counter(1), exposure, ct);
        var observedDeadline = new TaskCompletionSource<TimeSpan?>(TaskCreationOptions.RunContinuationsAsynchronously);
        await server.ReplaceInterceptorsAsync([SharpLinkInterceptorRegistration.Response<int>((value, context) =>
        {
            if (context.Call.Metadata == null) observedDeadline.TrySetResult(context.GetRemainingDeadline());
            return value;
        })], cancellationToken: ct);
        IAsyncEnumerator<int>? deferred = null;
        var calls = 0;
        var candidate = new Counter(2)
        {
            Nested = (value, _) =>
            {
                Interlocked.Increment(ref calls);
                if (value < 0) throw new InvalidOperationException("Probe failed.");
                return ValueTask.FromResult(value);
            }
        };
        var rollout = await service.StageServiceAsync(candidate, cancellationToken: ct);
        await rollout.UpdateHealthAsync(new(2, 50), cancellationToken: ct);
        var contract = (await rollout.SetWeightAsync(100, cancellationToken: ct)).AffectedContracts.Single();
        await server.StartAsync(ct);
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddSharpLinkNode("client", b => b.DialPipe("monitor", pipe).DialPipe("ordinary", pipe + "-app")
                .AllowAnonymous("monitor", "ordinary"))
            .AddSharpLinkProbeHealthCheck<INodeV5Counter>("client", "pass", "monitor", TimeSpan.FromSeconds(5),
                async (proxy, token) => await proxy.Add(40, token) == 42)
            .AddSharpLinkProbeHealthCheck<INodeV5Counter>("client", "stream", "monitor", TimeSpan.FromSeconds(5),
                async (proxy, token) =>
                {
                    deferred = proxy.Count(1, token).GetAsyncEnumerator(token);
                    await using var reader = proxy.Count(1, token).GetAsyncEnumerator(token);
                    return await reader.MoveNextAsync() && reader.Current == 2 && !await reader.MoveNextAsync();
                })
            .AddSharpLinkProbeHealthCheck<INodeV5Counter>("client", "fail", "monitor", TimeSpan.FromSeconds(5),
                async (proxy, token) => await proxy.Add(-10, token) == 42)
            .AddSharpLinkProbeHealthCheck<INodeV5Counter>("client", "negative", "monitor", TimeSpan.FromSeconds(5),
                (_, _) => ValueTask.FromResult(false))
            .AddSharpLinkProbeHealthCheck<INodeV5Counter>("client", "denied", "ordinary", TimeSpan.FromSeconds(5),
                async (proxy, token) => await proxy.Add(40, token) == 42);
        using var host = builder.Build();
        await host.StartAsync(ct);
        var client = host.Services.GetRequiredService<ISharpLinkNodeAccessor>().GetNode("client");
        await using var monitor = await client.CreateTargetAsync("monitor", new(["monitor"]), ct);
        await using var ordinary = await client.CreateTargetAsync("ordinary", new(["ordinary"]), ct);
        await Task.WhenAll(monitor.WaitForReadyAsync(TimeSpan.FromSeconds(5), ct),
            ordinary.WaitForReadyAsync(TimeSpan.FromSeconds(5), ct));
        var checks = host.Services.GetRequiredService<HealthCheckService>();
        var health = await checks.CheckHealthAsync(ct);
        Check(health.Entries["pass"].Status == HealthStatus.Healthy && calls == 2,
            "The authenticated probe missed the candidate or an unauthorized probe entered it.");
        Check(observedDeadline.Task.IsCompletedSuccessfully && await observedDeadline.Task <= TimeSpan.FromSeconds(5),
            "The transport leaked probe headers to the handler or ignored the shorter probe deadline.");
        Check(health.Entries["stream"].Status == HealthStatus.Healthy && candidate.Produced == 1,
            "The stream probe failed to complete on the candidate.");
        await using (var reader = deferred!)
            await ExpectAsync<InvalidOperationException>(() => reader.MoveNextAsync().AsTask(),
                error => error is not ObjectDisposedException && candidate.Produced == 1);
        CheckBlocked(health, "fail", "probe");
        CheckBlocked(health, "denied", "probe");
        CheckBlocked(health, "negative", "probe");
        var binding = server.Peers.Sessions.Single(s => s.EndpointName == "monitor").SessionId;
        Check(rollout.GetHealth(binding, contract) == default, "A successful or failed probe changed candidate health.");
        var headers = new RpcProxyOptions
        {
            Metadata = new SharpLinkMetadata(new KeyValuePair<string, string>("sharplink.health-probe", "1"))
        };
        Check(await monitor.CreateProxy<INodeV5Counter>(headers).Service.Add(40, ct) == 42 &&
            rollout.GetHealth(binding, contract) == new RpcRolloutHealth(1, 0, false),
            "An ordinary request on the same binding lost its sample.");
        Check(await ordinary.CreateProxy<INodeV5Counter>(headers).Service.Add(40, ct) == 42,
            "An application metadata key required probe permission.");
        await host.StopAsync(ct);
    }

    [Test]
    public async Task HostedBusinessProbeDeadlineBoundsAnUncooperativeDelegateAndPreservesCallerCancellation()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var pipe = "n5-health-time-" + Guid.NewGuid().ToString("N");
        var clock = new ManualTimeProvider();
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api").Build();
        await server.StartAsync(ct);
        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddSharpLinkNode("client", b => b.DialPipe("hub", pipe).AllowAnonymous("hub")
                .ConfigureRuntime(r => r.UseTimeProvider(clock)))
            .AddSharpLinkProbeHealthCheck<INodeV5Counter>("client", "probe", "cluster", TimeSpan.FromSeconds(2),
                (_, token) => { entered.TrySetResult(token); return new(release.Task); });
        using var host = builder.Build();
        await host.StartAsync(ct);
        var client = host.Services.GetRequiredService<ISharpLinkNodeAccessor>().GetNode("client");
        var checks = host.Services.GetRequiredService<HealthCheckService>();
        await using var target = await client.CreateTargetAsync("cluster", new(["hub"]), ct);
        await target.WaitForReadyAsync(Timeout.InfiniteTimeSpan, ct);
        try
        {
            var pending = checks.CheckHealthAsync(ct);
            var token = await entered.Task.WaitAsync(ct);
            clock.Advance(TimeSpan.FromSeconds(2));
            CheckBlocked(await pending.WaitAsync(ct), "probe", "probe_timeout");
            Check(token.IsCancellationRequested && !ct.IsCancellationRequested && !release.Task.IsCompleted,
                "The probe did not have an independent deadline.");

            entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            using var caller = CancellationTokenSource.CreateLinkedTokenSource(ct);
            pending = checks.CheckHealthAsync(caller.Token);
            token = await entered.Task.WaitAsync(ct);
            await caller.CancelAsync();
            await ExpectAsync<OperationCanceledException>(() => pending.WaitAsync(ct), _ => token.IsCancellationRequested);
        }
        finally { release.TrySetException(new InvalidOperationException("Late probe failure.")); }
        await host.StopAsync(ct);
    }

    [Test]
    public async Task HostedBusinessProbeCannotCertifyAReplacementTarget()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var pipe = "n5-health-revision-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api").Build();
        await server.StartAsync(ct);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddSharpLinkNode("client", b => b.DialPipe("hub", pipe).AllowAnonymous("hub"))
            .AddSharpLinkProbeHealthCheck<INodeV5Counter>("client", "probe", "cluster", TimeSpan.FromSeconds(10),
                (_, _) => { entered.TrySetResult(); return new(release.Task); });
        using var host = builder.Build();
        await host.StartAsync(ct);
        var client = host.Services.GetRequiredService<ISharpLinkNodeAccessor>().GetNode("client");
        var checks = host.Services.GetRequiredService<HealthCheckService>();
        await using var target = await client.CreateTargetAsync("cluster", new(["hub"]), ct);
        await target.WaitForReadyAsync(TimeSpan.FromSeconds(5), ct);
        var pending = checks.CheckHealthAsync(ct);
        try
        {
            await entered.Task.WaitAsync(ct);
            await target.ReplaceAsync(new(["hub"]), TimeSpan.FromSeconds(5), cancellationToken: ct);
        }
        finally { release.TrySetResult(true); }
        CheckBlocked(await pending.WaitAsync(ct), "probe", "target");
        Check((await checks.CheckHealthAsync(ct)).Status == HealthStatus.Healthy, "A fresh check missed the new pool.");
        await host.StopAsync(ct);
    }

    [Test]
    public async Task HostedHealthRegistrationRejectsInvalidRequirementsBeforeRegisteringANode()
    {
        var services = new ServiceCollection();
        foreach (var timeout in new[] { TimeSpan.Zero, Timeout.InfiniteTimeSpan, TimeSpan.FromDays(2) })
            await ExpectAsync<ArgumentOutOfRangeException>(() => Task.FromResult(
                services.AddSharpLinkProbeHealthCheck<INodeV5Counter>("client", "probe", "target", timeout,
                    (_, _) => ValueTask.FromResult(true))), _ => true);
        await ExpectAsync<ArgumentException>(() => Task.FromResult(
            services.AddSharpLinkReadinessCheck("local", "ready", [("api", typeof(string))])), _ => true);
        await ExpectAsync<ArgumentException>(() => Task.FromResult(
            services.AddSharpLinkReadinessCheck("local", "ready", [(" ", null)])), _ => true);
        Check(services.Count == 0, "A rejected health check left a partial host plan.");
    }
}
