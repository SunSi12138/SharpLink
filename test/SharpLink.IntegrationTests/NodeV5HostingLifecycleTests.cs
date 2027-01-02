using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using SharpLink.Hosting;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    private sealed class RollbackDialer(Func<ValueTask> dispose) : IClientTransportFactory
    {
        public ValueTask<ITransportConnection> ConnectAsync(CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Unexpected dial.");

        public ValueTask DisposeAsync() => dispose();
    }

    [Test]
    public async Task DisposingAnUnstartedHostReturnsNamedNodeLeasesWithoutBindingTcp()
    {
        // Keep the port occupied through disposal so any eager bind fails without a free-port race.
        using var occupied = new TcpListener(IPAddress.Loopback, 0) { ExclusiveAddressUse = true };
        occupied.Start();
        var port = ((IPEndPoint)occupied.LocalEndpoint).Port;
        using var runtime = new SharpLinkRuntimeContextBuilder().Build();
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddSharpLinkNode("local", b => b.UseRuntimeContext(runtime)
                .ListenTcp("api", IPAddress.Loopback, port).AllowAnonymous("api"))
            .AddSharpLinkNode("remote", b => b.UseRuntimeContext(runtime).Gateway("api").AllowAnonymous("api"));
        SharpLinkNode local, remote;
        using (var host = builder.Build())
        {
            local = host.Services.GetRequiredKeyedService<SharpLinkNode>("local");
            remote = host.Services.GetRequiredKeyedService<SharpLinkNode>("remote");
            Check(local.State == NodeState.Created && remote.State == NodeState.Created && EndpointLeases(runtime) == 2,
                "Resolving named nodes started them or lost a runtime lease.");
            runtime.Dispose();
            _ = runtime.Codecs.GetCodec<int>();
        }
        Check(local.State == NodeState.Stopped && remote.State == NodeState.Stopped && EndpointLeases(runtime) == 0,
            "Host disposal left an unstarted node or its runtime lease behind.");
        await ExpectAsync<ObjectDisposedException>(() => Task.FromResult(runtime.Codecs.GetCodec<int>()), _ => true);
    }

    [Test]
    public async Task FailedHostStartupRollsBackNamedNodesInReverseOrder()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        using var runtime = new SharpLinkRuntimeContextBuilder().Build();
        var startup = new InvalidOperationException("Third node failed.");
        var releasing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstReleased = 0;
        var secondReleased = 0;
        var services = new ServiceCollection();
        services.AddSharpLinkNode("first", b => b.UseRuntimeContext(runtime).AllowAnonymous("api")
            .Dial("api", () => new RollbackDialer(() =>
            {
                Interlocked.Increment(ref firstReleased);
                return default;
            })));
        services.AddSharpLinkNode("second", b => b.UseRuntimeContext(runtime).AllowAnonymous("api")
            .Dial("api", () => new RollbackDialer(async () =>
            {
                releasing.TrySetResult();
                await finish.Task.WaitAsync(ct);
                Interlocked.Increment(ref secondReleased);
            })));
        services.AddSharpLinkNode("third", b => b.UseRuntimeContext(runtime).AllowAnonymous("api")
            .Dial("api", () => throw startup));
        await using var provider = services.BuildServiceProvider();
        // Force the opposite construction order. Rollback must follow actual startup.
        var third = provider.GetRequiredKeyedService<SharpLinkNode>("third");
        var second = provider.GetRequiredKeyedService<SharpLinkNode>("second");
        var first = provider.GetRequiredKeyedService<SharpLinkNode>("first");
        var hosted = (IHostedService)provider.GetRequiredService<ISharpLinkNodeAccessor>();
        runtime.Dispose();
        var start = hosted.StartAsync(ct);
        bool reversed;
        try
        {
            await releasing.Task.WaitAsync(ct);
            reversed = first.State == NodeState.Running && firstReleased == 0;
        }
        finally { finish.TrySetResult(); }
        await ExpectAsync<InvalidOperationException>(() => start, e => ReferenceEquals(e, startup));
        Check(reversed, "Rollback stopped an earlier node before its dependent had released its transport.");
        Check(firstReleased == 1 && secondReleased == 1 && first.State == NodeState.Stopped &&
            second.State == NodeState.Stopped && third.State == NodeState.Faulted, "Rollback leaked a named node.");
        await ExpectAsync<ObjectDisposedException>(() => Task.FromResult(runtime.Codecs.GetCodec<int>()), _ => true);
    }

    [Test]
    public async Task HostDeadlineEndsBothNodeDrainsButKeepsTheSharedRuntimeUntilLastReturn()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        using var runtime = new SharpLinkRuntimeContextBuilder().Build();
        var services = new ServiceCollection();
        foreach (var name in new[] { "first", "second" })
            services.AddSharpLinkNode(name, b => b.UseRuntimeContext(runtime).Gateway("api").AllowAnonymous("api"));
        await using var provider = services.BuildServiceProvider();
        var accessor = provider.GetRequiredService<ISharpLinkNodeAccessor>();
        var hosted = (IHostedService)accessor;
        await hosted.StartAsync(ct);
        var first = accessor.GetNode("first");
        var second = accessor.GetNode("second");
        runtime.Dispose();
        var a = new Counter(1);
        var b = new Counter(2);
        async Task<RpcServiceCall<INodeV5Counter>> Hold(SharpLinkNode node, Counter service, DeadlineCancellation source)
        {
            var registration = await node.CreateServiceAsync<INodeV5Counter>(_ => service, RpcLifetime.Call, Expose.On("api"), ct);
            var method = node.ResolveContract(typeof(INodeV5Counter)).Contract.Methods.Single(x => x.Name == "Add");
            return await registration.AcquireGatewayAsync("api", method.MethodId, new("s", null), source.Token,
                cancellation: source);
        }

        using var left = new DeadlineCancellation(Timeout.InfiniteTimeSpan, runtime.TimeProvider, ct);
        using var right = new DeadlineCancellation(Timeout.InfiniteTimeSpan, runtime.TimeProvider, ct);
        await using var firstLease = await Hold(first, a, left);
        await using var secondLease = await Hold(second, b, right);
        using var deadline = new CancellationTokenSource();
        var stop = hosted.StopAsync(deadline.Token);
        Check(first.State == NodeState.Draining && second.State == NodeState.Draining &&
            !left.Token.IsCancellationRequested && !right.Token.IsCancellationRequested, "Drains did not start together.");
        await deadline.CancelAsync();
        await ExpectAsync<OperationCanceledException>(() => stop, _ => !ct.IsCancellationRequested);
        await Task.WhenAll(first.StopAsync(TimeSpan.Zero), second.StopAsync(TimeSpan.Zero)).WaitAsync(ct);
        var cleanup = hosted.StopAsync(ct);
        Check(left.Token.IsCancellationRequested && right.Token.IsCancellationRequested &&
            !cleanup.IsCompleted && a.Released == 0 && b.Released == 0, "The host lost physical ownership at its deadline.");
        await secondLease.DisposeAsync();
        await second.DisposeAsync();
        Check(b.Released == 1 && a.Released == 0 && !cleanup.IsCompleted, "The first node lost its lease.");
        _ = runtime.Codecs.GetCodec<int>();
        await firstLease.DisposeAsync();
        await cleanup;
        Check(a.Released == 1 && b.Released == 1, "A call was released more than once.");
        await ExpectAsync<ObjectDisposedException>(() => Task.FromResult(runtime.Codecs.GetCodec<int>()), _ => true);
    }

    [Test]
    [Arguments(RpcLifetime.Singleton, ServiceLifetime.Singleton)]
    [Arguments(RpcLifetime.Session, ServiceLifetime.Scoped)]
    [Arguments(RpcLifetime.Call, ServiceLifetime.Transient)]
    public async Task NamedHostLeavesServiceDisposalWithTheCorrectContainer(RpcLifetime rpc, ServiceLifetime lifetime)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var pipe = "n5-host-lifetime-" + Guid.NewGuid().ToString("N");
        var builder = Host.CreateApplicationBuilder();
        var created = new List<Counter>();
        builder.Services.Add(ServiceDescriptor.Describe(typeof(Counter), _ =>
        {
            var instance = new Counter(created.Count + 1);
            created.Add(instance);
            return instance;
        }, lifetime));
        builder.Services.AddSharpLinkNode("api", b => b.ListenPipe("pipe", pipe).AllowAnonymous("pipe"))
            .AddSharpLinkService<INodeV5Counter, Counter>("api", Expose.On("pipe"), rpc)
            .AddSharpLinkNode("client", b => b.DialPipe("hub", pipe).AllowAnonymous("hub"))
            .AddSharpLinkTargetHealthCheck("client", "cluster");
        using (var host = builder.Build())
        {
            await host.StartAsync(ct);
            var client = host.Services.GetRequiredService<ISharpLinkNodeAccessor>().GetNode("client");
            var checks = host.Services.GetRequiredService<HealthCheckService>();
            var health = await checks.CheckHealthAsync(ct);
            Check(health.Entries["sharplink_node:client"].Status == HealthStatus.Healthy &&
                health.Entries["sharplink_target:client:cluster"].Status == HealthStatus.Unhealthy,
                "A missing target changed local liveness.");
            await using var target = await client.CreateTargetAsync("cluster", new(["hub"]), ct);
            await target.WaitForReadyAsync(TimeSpan.FromSeconds(10), ct);
            health = await checks.CheckHealthAsync(ct);
            Check(health.Entries["sharplink_target:client:cluster"].Status == HealthStatus.Healthy && created.Count == 0,
                "Target readiness failed or eagerly activated a business service.");
            var proxy = target.GetProxy<INodeV5Counter>();
            Check(await proxy.Add(0, ct) == 1 && await proxy.Add(0, ct) == (rpc == RpcLifetime.Call ? 2 : 1),
                "Repeated calls used the wrong activation.");
            var other = (await client.OpenSessionAsync("hub", ct)).GetProxy<INodeV5Counter>();
            var expected = rpc == RpcLifetime.Singleton ? 1 : rpc == RpcLifetime.Session ? 2 : 3;
            Check(await other.Add(0, ct) == expected && created.Count == expected, "Session ownership crossed scopes.");
            await host.StopAsync(ct);
            Check(created.All(c => c.Released == (rpc == RpcLifetime.Singleton ? 0 : 1)),
                "Stopping the host released a root singleton or lost a scope.");
        }
        Check(created.All(c => c.Released == 1), "Disposing the host leaked or double-disposed a DI service.");
    }

    [Test]
    public async Task ConcurrentHostStartsPublishServicesOnceAndCancelOnlyTheJoiningWait()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var listener = new FailingAcceptLoop();
        var services = new ServiceCollection();
        services.AddSharpLinkNode("first", b => b.Gateway("api").AllowAnonymous("api"))
            .AddSharpLinkService<INodeV5Counter, Counter>("first", Expose.On("api"))
            .AddSharpLinkNode("second", b => b.Listen("api", async token =>
            {
                entered.SetResult();
                await resume.Task.WaitAsync(token);
                return listener;
            }).AllowAnonymous("api"));
        await using var provider = services.BuildServiceProvider();
        var accessor = provider.GetRequiredService<ISharpLinkNodeAccessor>();
        var hosted = (IHostedService)accessor;
        var start = hosted.StartAsync(ct);
        try
        {
            await entered.Task.WaitAsync(ct);
            using var waiter = new CancellationTokenSource();
            var joined = hosted.StartAsync(waiter.Token);
            await waiter.CancelAsync();
            await ExpectAsync<OperationCanceledException>(() => joined.WaitAsync(ct), e => e.CancellationToken == waiter.Token);
            Check(!start.IsCompleted && accessor.TryGetNode("first", out _) && !accessor.TryGetNode("second", out _),
                "Canceling a joining host start rolled back the active startup.");
        }
        finally { resume.TrySetResult(); }
        await start.WaitAsync(ct);
        await hosted.StartAsync(ct);
        Check(accessor.TryGetNode("first", out _) && accessor.TryGetNode("second", out _), "Missing named node.");
        await hosted.StopAsync(ct);
        Check(listener.Disposed == 1, "Repeated host starts duplicated transport ownership.");
    }

    [Test]
    public async Task StopDuringKeyedNodeConfigurationOwnsTheUnstartedNode()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        using var runtime = new SharpLinkRuntimeContextBuilder().Build();
        var services = new ServiceCollection();
        IHostedService hosted = null!;
        Task stop = null!;
        var prepared = 0;
        services.AddSharpLinkNode("node", b =>
        {
            stop = hosted.StopAsync(ct);
            b.UseRuntimeContext(runtime).AllowAnonymous("api").Dial("api", () =>
            {
                Interlocked.Increment(ref prepared);
                return new RollbackDialer(() => default);
            });
        });
        await using var provider = services.BuildServiceProvider();
        var accessor = provider.GetRequiredService<ISharpLinkNodeAccessor>();
        hosted = (IHostedService)accessor;
        await ExpectAsync<InvalidOperationException>(() => hosted.StartAsync(ct).WaitAsync(ct), _ => true);
        await stop.WaitAsync(ct);
        var node = provider.GetRequiredKeyedService<SharpLinkNode>("node");
        Check(prepared == 0 && node.State == NodeState.Stopped && !accessor.TryGetNode("node", out _),
            "The host started or lost a node constructed during shutdown.");
        runtime.Dispose();
        await ExpectAsync<ObjectDisposedException>(() => Task.FromResult(runtime.Codecs.GetCodec<int>()), _ => true);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FailedConfigurationReleasesOnlyItsProvidersNestedNodes(bool preResolve)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        using var runtime = new SharpLinkRuntimeContextBuilder().Build();
        var failure = new InvalidOperationException("Failure after resolving the next node.");
        IServiceProvider root = null!;
        SharpLinkNode nested = null!;
        var services = new ServiceCollection();
        services.AddSharpLinkNode("first", _ =>
        {
            nested = root.GetRequiredKeyedService<SharpLinkNode>("second");
            throw failure;
        }).AddSharpLinkNode("second", b => b.UseRuntimeContext(runtime).Gateway("api").AllowAnonymous("api"));
        await using var provider = services.BuildServiceProvider();
        await using var other = services.BuildServiceProvider();
        root = provider;
        var unrelated = other.GetRequiredKeyedService<SharpLinkNode>("second");
        if (preResolve) _ = provider.GetRequiredKeyedService<SharpLinkNode>("second");
        var hosted = (IHostedService)provider.GetRequiredService<ISharpLinkNodeAccessor>();
        await ExpectAsync<InvalidOperationException>(() => hosted.StartAsync(ct).WaitAsync(ct), e => ReferenceEquals(e, failure));
        Check(nested.State == NodeState.Stopped && unrelated.State == NodeState.Created,
            "Rollback lost a nested node or crossed provider boundaries.");
        await hosted.StopAsync(ct);
        runtime.Dispose();
        _ = runtime.Codecs.GetCodec<int>();
        await ((IHostedService)other.GetRequiredService<ISharpLinkNodeAccessor>()).StopAsync(ct);
        Check(unrelated.State == NodeState.Stopped, "Stopping before startup lost a pre-resolved node.");
        await ExpectAsync<ObjectDisposedException>(() => Task.FromResult(runtime.Codecs.GetCodec<int>()), _ => true);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ListenerCannotJoinItsOwnHostLifecycle(bool stop)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var observer = new CancellationTokenSource();
        var services = new ServiceCollection();
        IHostedService hosted = null!;
        services.AddSharpLinkNode("api", b => b.Listen("in", async _ =>
        {
            await Task.Yield();
            var join = stop ? hosted.StopAsync(observer.Token) : hosted.StartAsync(observer.Token);
            // Break the cycle on a regression so provider disposal never hangs.
            if (!join.IsCompleted) await observer.CancelAsync();
            await join;
            return new FailingAcceptLoop();
        }).AllowAnonymous("in"));
        await using var provider = services.BuildServiceProvider();
        hosted = (IHostedService)provider.GetRequiredService<ISharpLinkNodeAccessor>();
        await ExpectAsync<InvalidOperationException>(() => hosted.StartAsync(guard.Token).WaitAsync(guard.Token),
            error => error.Message.Contains("cannot await its own host", StringComparison.Ordinal));
        await hosted.StopAsync(guard.Token);
        Check(!observer.IsCancellationRequested, "A listener waited on its own host.");
    }

    [Test]
    public async Task TransportDisposalCannotJoinItsOwnHostShutdown()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var observer = new CancellationTokenSource();
        var services = new ServiceCollection();
        IHostedService hosted = null!;
        var disposed = 0;
        services.AddSharpLinkNode("api", b => b.AllowAnonymous("out").Dial("out", () => new RollbackDialer(async () =>
        {
            await Task.Yield();
            var join = hosted.StopAsync(observer.Token);
            if (!join.IsCompleted) await observer.CancelAsync();
            await ExpectAsync<InvalidOperationException>(() => join,
                error => error.Message.Contains("cannot await its own host", StringComparison.Ordinal));
            Interlocked.Increment(ref disposed);
        })));
        await using var provider = services.BuildServiceProvider();
        hosted = (IHostedService)provider.GetRequiredService<ISharpLinkNodeAccessor>();
        await hosted.StartAsync(guard.Token);
        await hosted.StopAsync(guard.Token);
        Check(disposed == 1 && !observer.IsCancellationRequested, "A disposal callback waited on its own shutdown.");
    }

    [Test]
    public async Task CircularKeyedNodeConfigurationFailsBeforeReenteringUserCode()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var services = new ServiceCollection();
        IServiceProvider root = null!;
        var attempts = 0;
        var secondEntered = false;
        services.AddSharpLinkNode("first", b =>
        {
            if (++attempts > 1) throw new InvalidOperationException("Recursive configuration.");
            b.UseRuntimeContext(root.GetRequiredKeyedService<SharpLinkNode>("second").RuntimeContext);
        }).AddSharpLinkNode("second", b =>
        {
            secondEntered = true;
            b.UseRuntimeContext(root.GetRequiredKeyedService<SharpLinkNode>("first").RuntimeContext);
        });
        await using var provider = services.BuildServiceProvider();
        root = provider;
        var hosted = (IHostedService)root.GetRequiredService<ISharpLinkNodeAccessor>();
        var start = hosted.StartAsync(guard.Token);
        await ExpectAsync<InvalidOperationException>(() => start.WaitAsync(guard.Token), _ => true);
        await ExpectAsync<InvalidOperationException>(() => hosted.StartAsync(guard.Token).WaitAsync(guard.Token),
            error => ReferenceEquals(error, start.Exception?.InnerException));
        Check(secondEntered && attempts == 1, "A dependency cycle did not stop at the recursive resolution.");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AKeyedNodeCollisionCannotTransferAnExternalNodeToTheHost(bool externalFirst)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var external = SharpLinkNode.CreateBuilder().Gateway("other").AllowAnonymous("other").Build();
        var services = new ServiceCollection();
        IServiceCollection Register() => services.AddSharpLinkNode("api", b => b.Gateway("local").AllowAnonymous("local"));
        static bool Conflict(InvalidOperationException error) => error.Message.Contains("api", StringComparison.Ordinal);
        if (externalFirst)
        {
            services.AddKeyedSingleton("api", external);
            await ExpectAsync<InvalidOperationException>(() => Task.FromResult(Register()), Conflict);
        }
        else
        {
            Register();
            services.AddKeyedSingleton("api", external);
            await using var provider = services.BuildServiceProvider();
            var hosted = (IHostedService)provider.GetRequiredService<ISharpLinkNodeAccessor>();
            await ExpectAsync<InvalidOperationException>(() => hosted.StartAsync(guard.Token).WaitAsync(guard.Token), Conflict);
        }
        Check(external.State == NodeState.Created, "The host started or released a conflicting external node.");
    }
}
