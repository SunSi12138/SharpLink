using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using SharpLink.Hosting;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    public async Task NamedHostDefersBindingSharesRuntimeAndOwnsSessionScopeExactlyOnce()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        using var runtime = new SharpLinkRuntimeContextBuilder().Build();
        var pipe = "n5-host-" + Guid.NewGuid().ToString("N");
        var builder = Host.CreateApplicationBuilder();
        var owned = new List<Counter>();
        builder.Services.AddScoped(provider =>
        {
            var item = new Counter(owned.Count + 1);
            owned.Add(item);
            return item;
        });
        builder.Services.AddSharpLinkNode("local", b => b.ListenPipe("pipe", pipe).AllowAnonymous("pipe"))
            .AddSharpLinkNode("local", b => b.UseRuntimeContext(runtime))
            .AddSharpLinkService<INodeV5Counter, Counter>("local", Expose.On("pipe"), RpcLifetime.Session)
            .AddSharpLinkNode("remote", b => b.UseRuntimeContext(runtime).DialPipe("local", pipe).AllowAnonymous("local"));
        using var host = builder.Build();
        var accessor = host.Services.GetRequiredService<ISharpLinkNodeAccessor>();
        var built = host.Services.GetRequiredKeyedService<SharpLinkNode>("local");
        Check(built.State == NodeState.Created && !accessor.TryGetNode("local", out _), "Build started a listener.");
        await host.StartAsync(ct);
        var local = accessor.GetNode("local");
        var remote = accessor.GetNode("remote");
        Check(ReferenceEquals(built, local) && ReferenceEquals(local.RuntimeContext, remote.RuntimeContext),
            "The host created a duplicate node or lost the shared context.");
        var health = await host.Services.GetRequiredService<HealthCheckService>().CheckHealthAsync(ct);
        Check(health.Entries["sharplink_node:local"].Status == HealthStatus.Healthy, "Local readiness was not published.");
        var first = await remote.ConnectAsync("local", ct);
        var second = await remote.OpenSessionAsync("local", ct);
        Check(await first.GetProxy<INodeV5Counter>().Add(0, ct) == 1, "Missing first scope.");
        Check(await first.GetProxy<INodeV5Counter>().Add(0, ct) == 1, "Scope changed within one session.");
        Check(await second.GetProxy<INodeV5Counter>().Add(0, ct) == 2, "Scope was shared between sessions.");
        await host.StopAsync(ct);
        Check(owned.Count == 2 && owned.All(c => c.Released == 1), "Container ownership was lost or duplicated.");
        Check(!accessor.TryGetNode("remote", out _), "Stopped node still visible.");
    }

    [Test]
    public async Task TargetCountsDistinctEndpointsAndKeepsTheLastReadyGeneration()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var pipe = "n5-target-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api").Build();
        await using var api = await server.CreateServiceAsync<INodeV5Counter>(new Counter(12), Expose.On("api"), ct);
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("a", pipe).DialPipe("b", pipe + "-missing")
            .AllowAnonymous("a", "b").Build();
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var options = new NodeTargetOptions(["a"])
        {
            SessionsPerEndpoint = 2,
            MinimumReadySessions = 2,
            RequiredContracts = [typeof(INodeV5Counter)]
        };
        await using var target = await client.CreateTargetAsync("cluster", options, ct);
        await target.WaitForReadyAsync(TimeSpan.FromSeconds(5), ct);
        Check(target.Status is { ReadyEndpoints: 1, ReadySessions: 2, IsReady: true }, "Endpoint and session counts were conflated.");
        var proxy = target.GetProxy<INodeV5Counter>();
        Check(await proxy.Add(30, ct) == 42, "Initial target unusable.");
        await ExpectAsync<RpcChangeException>(() => target.ReplaceAsync(new(["b"]), TimeSpan.FromMilliseconds(100),
            cancellationToken: ct).AsTask(), e => e.Code == RpcChangeCode.DeadlineExceeded);
        Check(target.Revision == 1 && await proxy.Add(30, ct) == 42, "An unready candidate was published.");
        var empty = await target.RefreshAsync(_ => ValueTask.FromResult(new NodeTargetResolution(5, new([]))),
            TimeSpan.FromSeconds(1), ct);
        await empty!.Retirement.WaitAsync(ct);
        var stale = await target.RefreshAsync(_ => ValueTask.FromResult(new NodeTargetResolution(1, options)),
            TimeSpan.FromSeconds(1), ct);
        Check(stale == null && target.Status.ReadySessions == 0, "Old resolver output revived a withdrawn target.");
        await ExpectAsync<SharpLinkException>(() => proxy.Add(30, ct).AsTask(), e => e.Code == SharpLinkErrorCode.Unavailable);
    }

    [Test]
    public async Task AdmissionCountsGatewayAndNativeLeasesAcrossPolicyRevisions()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var pipe = "n5-cap-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).Gateway("gateway")
            .AllowAnonymous("api", "gateway").UseLimits(new() { MaxCalls = 1, MaxQueuedCalls = 1 }).Build();
        await using var registration = await server.CreateServiceAsync<INodeV5Counter>(new Counter(2),
            Expose.On("api", "gateway"), ct);
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("remote", pipe).AllowAnonymous("remote").Build();
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var service = (await client.ConnectAsync("remote", ct)).GetProxy<INodeV5Counter>();
        var method = server.ResolveContract(typeof(INodeV5Counter)).Contract.Methods.Single(x => x.Name == "Add");
        await using var held = await registration.AcquireGatewayAsync("gateway", method.MethodId, new("gateway", null), ct);
        var next = service.Add(40, ct).AsTask();
        while (server.AdmissionSnapshot.Queued != 1) await Task.Delay(5, ct);
        Check(!next.IsCompleted && server.AdmissionSnapshot.Active == 1, "Shared quota did not block the native call.");
        await server.UpdateAdmissionAsync(new(2, 2, 2, 2, 1), cancellationToken: ct);
        Check(await next == 42, "Policy expansion did not wake the queued call.");
        await held.DisposeAsync();
        while (server.AdmissionSnapshot.Active != 0) await Task.Delay(5, ct);
        Check(server.AdmissionSnapshot.IdentityPartitions == 0, "Identity quota leaked.");
    }

    [Test]
    public async Task MeterDistinguishesCallbackDirectionFromTransportRole()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        using var listener = new MeterListener();
        var counts = new System.Collections.Concurrent.ConcurrentDictionary<(string, string), long>();
        listener.InstrumentPublished = (instrument, owner) =>
        {
            if (instrument.Name == "rpc.calls" && instrument.Meter.Name == "SharpLink")
                owner.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            string direction = "", role = "";
            foreach (var (key, item) in tags)
            {
                if (key == "rpc.direction") direction = (string)item!;
                if (key == "transport.role") role = (string)item!;
            }
            counts.AddOrUpdate((direction, role), value, (_, current) => current + value);
        });
        listener.Start();
        var pipe = "n5-tel-" + Guid.NewGuid().ToString("N");
        var reverse = new TaskCompletionSource<PeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("local", pipe).AllowAnonymous("local")
            .OnPeerConnected(peer => { reverse.SetResult(peer); return default; }).Build();
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("peer", pipe).AllowAnonymous("peer").Build();
        var nested = new Counter(2);
        await using var first = await server.CreateServiceAsync<INodeV5Counter>(nested, Expose.On("local"), ct);
        await using var second = await client.CreateServiceAsync<INodeV5Counter>(new Counter(3), Expose.On("peer"), ct);
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var session = await client.ConnectAsync("peer", ct);
        nested.Nested = (await reverse.Task.WaitAsync(ct)).GetProxy<INodeV5Counter>().Add;
        Check(await session.GetProxy<INodeV5Counter>().Add(37, ct) == 42, "Callback failed.");
        while (counts.Count < 4) await Task.Delay(5, ct);
        foreach (var direction in new[] { "inbound", "outbound" })
            foreach (var role in new[] { "dialer", "listener" })
                Check(counts[(direction, role)] == 1, "One RPC emitted multiple logical completions.");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task UserFactoryResolutionsStayOwnedByTheirOriginalScope(bool keyed)
    {
        var instances = new List<Counter>();
        Counter Make()
        {
            var service = new Counter(3);
            instances.Add(service);
            return service;
        }

        var services = new ServiceCollection();
        services.AddTransient(_ => Make());
        services.AddKeyedTransient("v5", (_, _) => Make());
        await using var provider = services.BuildServiceProvider(validateScopes: true);
        await using var node = SharpLinkNode.CreateBuilder().UseServiceProvider(provider)
            .Gateway("gateway").AllowAnonymous("gateway").Build();
        Counter Resolve(IServiceProvider sp) => keyed ? sp.GetRequiredKeyedService<Counter>("v5") : sp.GetRequiredService<Counter>();
        await using var registration = await node.CreateServiceAsync<INodeV5Counter>(Resolve, RpcLifetime.Call, Expose.On("gateway"));
        await node.StartAsync();
        var method = node.ResolveContract(typeof(INodeV5Counter)).Contract.Methods.Single(x => x.Name == "Add");
        await using (var lease = await registration.AcquireGatewayAsync("gateway", method.MethodId, new("s", null), default))
            Check(ReferenceEquals(lease.Instance, instances.Single()), "The transient was resolved more than once.");
        Check(instances.Single().Released == 1, "Both DI and the service generation disposed the resolved object.");

        var created = new Counter(7);
        await registration.ReplaceServiceAsync(sp => { _ = Resolve(sp); return created; }, RpcLifetime.Call);
        await using (var lease = await registration.AcquireGatewayAsync("gateway", method.MethodId, new("s", null), default))
            Check(ReferenceEquals(lease.Instance, created), "The factory instance was replaced by a scoped dependency.");
        Check(created.Released == 1 && instances.Count == 2 && instances.All(s => s.Released == 1),
            "A separately constructed object and its scoped dependency must each be disposed once.");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FactoryReturningAnEnumerableElementLeavesItsSingletonWithTheContainer(bool keyed)
    {
        var singleton = new Counter(3);
        var services = new ServiceCollection();
        if (keyed) services.AddKeyedSingleton<INodeV5Counter>("v5", (_, _) => singleton);
        else services.AddSingleton<INodeV5Counter>(_ => singleton);
        await using (var provider = services.BuildServiceProvider(validateScopes: true))
        {
            await using var node = SharpLinkNode.CreateBuilder().UseServiceProvider(provider)
                .Gateway("gateway").AllowAnonymous("gateway").Build();
            INodeV5Counter Resolve(IServiceProvider sp) => keyed
                ? sp.GetKeyedServices<INodeV5Counter>("v5").Single() : sp.GetServices<INodeV5Counter>().Single();
            await using var registration = await node.CreateServiceAsync<INodeV5Counter>(Resolve, RpcLifetime.Call, Expose.On("gateway"));
            await node.StartAsync();
            var method = node.ResolveContract(typeof(INodeV5Counter)).Contract.Methods.Single(x => x.Name == "Add");
            for (var i = 0; i < 2; i++)
            {
                await using (var lease = await registration.AcquireGatewayAsync("gateway", method.MethodId, new("s", null), default))
                    Check(ReferenceEquals(lease.Instance, singleton), "The selected service was not the container singleton.");
                Check(singleton.Released == 0, "A call scope disposed the container singleton.");
            }
            await registration.RemoveServiceAsync();
            Check(singleton.Released == 0, "Removing a service disposed a container-owned object.");
        }
        Check(singleton.Released == 1, "The root container did not release its singleton exactly once.");
    }

    [Test]
    public async Task HostCancellationStopsWaitingForPhysicalReleaseAndAnotherObserverCanRejoin()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var services = new ServiceCollection();
        services.AddSharpLinkNode("server", b => b.Gateway("gateway").AllowAnonymous("gateway"));
        await using var provider = services.BuildServiceProvider();
        var accessor = provider.GetRequiredService<ISharpLinkNodeAccessor>();
        var hosted = (IHostedService)accessor;
        await hosted.StartAsync(ct);
        var node = accessor.GetNode("server");
        var service = new Counter(1);
        await using var registration = await node.CreateServiceAsync<INodeV5Counter>(_ => service, RpcLifetime.Call, Expose.On("gateway"), ct);
        var method = node.ResolveContract(typeof(INodeV5Counter)).Contract.Methods.Single(x => x.Name == "Add");
        var lease = await registration.AcquireGatewayAsync("gateway", method.MethodId, new("s", null), ct);
        Task other;
        try
        {
            await node.StopAsync(TimeSpan.Zero, ct);
            using var stop = new CancellationTokenSource();
            var interrupted = hosted.StopAsync(stop.Token);
            Check(!interrupted.IsCompleted, "Physical release was skipped.");
            await stop.CancelAsync();
            await ExpectAsync<OperationCanceledException>(() => interrupted.WaitAsync(ct), _ => !ct.IsCancellationRequested);
            other = hosted.StopAsync(ct);
            Check(!other.IsCompleted && service.Released == 0 && !accessor.TryGetNode("server", out _),
                "Host cancellation released an active service or left the node visible.");
        }
        finally { await lease.DisposeAsync(); }
        await other;
        Check(service.Released == 1, "Rejoining host cleanup released the factory instance twice.");
    }

    [Test]
    public async Task NamedHostKeepsTheOldSessionScopeUntilItsStreamAndAsyncCleanupFinish()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var pipe = "n5-host-replace-" + Guid.NewGuid().ToString("N");
        var previous = new HeldScope();
        var replacements = new List<Counter>();
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddScoped(_ => previous);
        builder.Services.AddScoped(_ =>
        {
            var counter = new Counter(30);
            replacements.Add(counter);
            return counter;
        });
        builder.Services.AddSharpLinkNode("server", b => b.ListenPipe("api", pipe).AllowAnonymous("api"))
            .AddSharpLinkNode("client", b => b.DialPipe("hub", pipe).AllowAnonymous("hub"));
        using (var host = builder.Build())
        {
            await host.StartAsync(ct);
            var nodes = host.Services.GetRequiredService<ISharpLinkNodeAccessor>();
            var server = nodes.GetNode("server");
            await using var service = await server.CreateServiceAsync<INodeV5Counter>(
                sp => sp.GetRequiredService<HeldScope>(), RpcLifetime.Session, Expose.On("api"), ct);
            await using var session = await nodes.GetNode("client").ConnectAsync("hub", ct);
            var proxy = session.GetProxy<INodeV5Counter>();
            await using var stream = proxy.Count(3, ct).GetAsyncEnumerator(ct);
            ChangeReceipt change;
            try
            {
                Check(await stream.MoveNextAsync() && stream.Current == 7, "Missing original stream prefix.");
                var invalidated = session.SchemaCatalogChanged;
                change = await service.ReplaceServiceAsync(sp => sp.GetRequiredService<Counter>(),
                    RpcLifetime.Session, service.Revision, ct);
                // Wait for this session to forget the old route before calling the same proxy.
                await invalidated.WaitAsync(ct);
                Check(await proxy.Add(12, ct) == 42 && await proxy.Add(13, ct) == 43 && replacements.Count == 1,
                    "The replacement did not reuse its own session scope.");
                Check(change.Retirement.RemainingStreams == 1 && !change.Retirement.WhenReleased.IsCompleted &&
                    previous.DisposeCalls == 0 && replacements.Single().Released == 0,
                    "Replacing the service released an active session scope.");

                previous.Release.SetResult();
                Check(await stream.MoveNextAsync() && stream.Current == 8 &&
                    await stream.MoveNextAsync() && stream.Current == 9 && !await stream.MoveNextAsync(),
                    "Replacement interrupted or redirected the original stream.");
                await previous.Disposing.Task.WaitAsync(ct);
                Check(previous.Disposals == 1 && change.Retirement.RemainingCalls == 0 &&
                    !change.Retirement.WhenReleased.IsCompleted, "Retirement passed an unfinished DI cleanup.");
                Check(await proxy.Add(14, ct) == 44, "Old scope disposal blocked the replacement.");
            }
            finally
            {
                previous.Release.TrySetResult();
                previous.DisposeRelease.TrySetResult();
            }
            await change.Retirement.WaitAsync(ct);
            Check(previous.DisposeCalls == 1 && replacements.Single().Released == 0 && session.IsActive,
                "Retiring the old generation affected the live session scope.");
            await host.StopAsync(ct);
            Check(replacements.Single().Released == 1, "Host shutdown left the replacement scope alive.");
        }
        Check(previous.DisposeCalls == 1 && replacements.Single().Released == 1,
            "Host disposal repeated session cleanup.");
    }
}
