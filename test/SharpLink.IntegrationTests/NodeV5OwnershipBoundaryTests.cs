using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using SharpLink.Interop.JsonRpc;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    private sealed class FailingAcceptLoop : IServerTransportListener
    {
        internal readonly TaskCompletionSource<ITransportConnection> Next =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Disposed;
        public EndPoint? LocalEndPoint => null;
        public ValueTask<ITransportConnection> AcceptAsync(CancellationToken cancellationToken = default)
            => new(Next.Task.WaitAsync(cancellationToken));
        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref Disposed);
            Stopped.TrySetResult();
            return default;
        }
    }

    [Test]
    public async Task RestartAfterAnAcceptFailurePreservesTheListenerFault()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var listener = new FailingAcceptLoop();
        await using var node = SharpLinkNode.CreateBuilder()
            .Listen("fault", _ => ValueTask.FromResult<IServerTransportListener>(listener))
            .AllowAnonymous("fault").Build();
        await node.StartAsync(ct);
        Check(node.State == NodeState.Running, "Listener failed before the startup barrier.");
        var failure = new InvalidOperationException("Listener terminated while accepting.");
        listener.Next.SetException(failure);
        await listener.Stopped.Task.WaitAsync(ct);
        await node.StopAsync(TimeSpan.Zero, ct);
        Check(node.State == NodeState.Faulted && ReferenceEquals(node.Fault, failure), "Lost the accept fault.");
        for (int i = 0; i < 2; i++)
        {
            await ExpectAsync<InvalidOperationException>(() => node.StartAsync(ct), e => ReferenceEquals(e, failure));
            await node.StopAsync(TimeSpan.Zero, ct);
        }
        await node.DisposeAsync();
        Check(listener.Disposed == 1, "A repeated lifecycle call disposed the listener twice.");
    }

    [Test]
    [Arguments(RpcLifetime.Singleton, false)]
    [Arguments(RpcLifetime.Call, false)]
    [Arguments(RpcLifetime.Singleton, true)]
    [Arguments(RpcLifetime.Call, true)]
    public async Task ResolvingTheServiceProviderInsideAFactoryPreservesContainerOwnership(RpcLifetime lifetime, bool keyed)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var singleton = new Counter(2);
        var services = new ServiceCollection();
        if (keyed) services.AddKeyedSingleton<INodeV5Counter>("inner", (_, _) => singleton);
        else services.AddSingleton<INodeV5Counter>(_ => singleton);
        await using (var provider = services.BuildServiceProvider(validateScopes: true))
        {
            await using (var node = SharpLinkNode.CreateBuilder().UseServiceProvider(provider)
                .Gateway("api").AllowAnonymous("api").Build())
            {
                INodeV5Counter Factory(IServiceProvider outer)
                {
                    var inner = outer.GetRequiredService<IServiceProvider>().GetService<IServiceProvider>()!;
                    return keyed ? inner.GetRequiredKeyedService<INodeV5Counter>("inner")
                        : inner.GetRequiredService<INodeV5Counter>();
                }
                await using var registration = await node.CreateServiceAsync<INodeV5Counter>(Factory, lifetime, Expose.On("api"), ct);
                await node.StartAsync(ct);
                var contract = node.ResolveContract(typeof(INodeV5Counter)).Contract;
                var method = contract.Methods.Single(m => m.Name == "Add");
                for (int i = 0; i < 2; i++)
                {
                    await using var lease = await registration.AcquireGatewayAsync("api", method.MethodId, new("peer", null), ct);
                    Check(ReferenceEquals(lease.Instance, singleton) && singleton.Released == 0,
                        "A factory-owned lease disposed the container's service.");
                }
            }
            Check(singleton.Released == 0, "The node disposed the root singleton.");
        }
        Check(singleton.Released == 1, "The container did not dispose its own singleton exactly once.");
    }

    private sealed class LocalSessionCounter(int id) : IJsonQuotaProbe, IAsyncDisposable
    {
        internal int Disposed;
        public ValueTask<int> Hold(int value, CancellationToken cancellationToken)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref Disposed) != 0, this);
            return new(id);
        }
        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref Disposed);
            return default;
        }
    }

    [Test]
    public async Task LocalGatewayDisposalCannotRetireAnotherDispatchersSession()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        await using var node = SharpLinkNode.CreateBuilder().Gateway("json").AllowAnonymous("json").Build();
        var counters = new List<LocalSessionCounter>();
        IJsonQuotaProbe Create(IServiceProvider provider)
        {
            var service = new LocalSessionCounter(counters.Count + 1);
            counters.Add(service);
            return service;
        }
        await using var registration = await node.CreateServiceAsync<IJsonQuotaProbe>(Create, RpcLifetime.Session,
            Expose.On("json"), ct);
        await node.StartAsync(ct);
        await using var first = new JsonRpcBridgeDispatcher();
        await using var second = new JsonRpcBridgeDispatcher();
        Check(first.LocalSessionId != second.LocalSessionId, "Local dispatchers reused their session identity.");
        first.RegisterService(registration, "json");
        second.RegisterService(registration, "json");
        Check(await Invoke(first) == 1 && await Invoke(first) == 1, "One local gateway created two session scopes.");
        Check(await Invoke(second) == 2 && counters.Count == 2, "Independent dispatchers shared a session.");
        await first.DisposeAsync();
        Check(counters[0].Disposed == 1 && counters[1].Disposed == 0 && await Invoke(second) == 2,
            "Closing one gateway retired a different session.");
        await second.DisposeAsync();
        Check(counters.Count == 2 && counters.All(x => x.Disposed == 1), "Local session lifetime did not balance.");

        async Task<int> Invoke(JsonRpcBridgeDispatcher gateway)
        {
            var reply = await gateway.HandleMessageAsync(
                """{"jsonrpc":"2.0","id":1,"method":"IJsonQuotaProbe.Hold","params":[1]}"""u8.ToArray(), ct);
            using var result = JsonDocument.Parse(reply!);
            return result.RootElement.GetProperty("result").GetInt32();
        }
    }

    [Test]
    public async Task DialerRequirementsRemainPartOfTargetReadinessAfterHandshake()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var pipe = "n5-required-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder()
            .ListenPipe("one", pipe).ListenPipe("two", pipe + "b").AllowAnonymous("one", "two").Build();
        await using var registration = await server.CreateServiceAsync<INodeV5Counter>(
            new Counter(1), Expose.On("one"), ct);
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("a", pipe).DialPipe("b", pipe + "b")
            .AllowAnonymous("a", "b").RequireContract<INodeV5Counter>("a").Build();
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        await using var target = await client.CreateTargetAsync("group", new(["a", "b"])
        {
            MinimumReadyEndpoints = 2,
            MinimumReadySessions = 2,
            AllowDegraded = true
        }, ct);
        await target.WaitForReadyAsync(TimeSpan.FromSeconds(5), ct);
        var peers = target.Current.SelectSessions();
        var constrained = peers.Single(s => s.EndpointName == "a");
        var independent = peers.Single(s => s.EndpointName == "b");
        var descriptor = client.ResolveContract(typeof(INodeV5Counter)).Contract;
        var view = new ContractView(descriptor.ContractId, default, descriptor.Methods);
        var old = await constrained.Bind(view).WaitAsync(ct);
        await registration.DisposeAsync();
        while (!old.Retired && constrained.IsActive) await Task.Delay(1, ct);
        Check(target.Status is { IsReady: false, ReadyEndpoints: 1, ReadySessions: 1 } &&
            ReferenceEquals(independent, target.Current.SelectSessions().Single()),
            "An endpoint whose required service was removed remained eligible.");
        await using var replacement = await server.CreateServiceAsync<INodeV5Counter>(
            new Counter(2), Expose.On("one"), ct);
        await target.WaitForReadyAsync(TimeSpan.FromSeconds(10), ct);
        var restored = target.Current.SelectSessions().Single(s => s.EndpointName == "a");
        Check(await restored.GetProxy<INodeV5Counter>().Add(40, ct) == 42 && independent.IsActive,
            "The recovered dialer did not rebind or disrupted an unrelated endpoint.");
    }
}
