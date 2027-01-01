using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Reflection;
using System.Runtime.Loader;
using Microsoft.Extensions.DependencyInjection;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    // Use the built JIT assemblies from the existing smoke project. Both plugins
    // implement services from AotContracts, and AotSmoke also owns local RPCs.
    private sealed class ModuleLoadContext(Assembly? contracts = null) : AssemblyLoadContext(isCollectible: true), IDisposable
    {
        protected override Assembly? Load(AssemblyName name)
        {
            if (contracts != null && AssemblyName.ReferenceMatchesDefinition(contracts.GetName(), name)) return contracts;
            // AotSmoke's generated initializer registers its referenced service manifest.
            return name.Name == "SharpLink.AotServices" ? LoadFixture("AotServices") : null;
        }

        internal Assembly LoadFixture(string name)
            => LoadFromAssemblyPath(Path.Combine(BuildPaths.Output("SharpLink.AotSmoke"), $"SharpLink.{name}.dll"));

        public void Dispose() => Unload();
    }

    private static ISharpLinkGeneratedAssemblyManifest InitializedManifest(Assembly assembly)
    {
        RuntimeHelpers.RunModuleConstructor(assembly.ManifestModule.ModuleHandle);
        return SharpLinkGeneratedAssemblyCatalog.CreateSnapshot().Single(item => item.OwnerAssembly == assembly);
    }

    private static object ModuleProxy(object peer, Type contract)
        => peer.GetType().GetMethod(nameof(PeerSession.GetProxy))!.MakeGenericMethod(contract).Invoke(peer, null)!;

    private static void CheckProxyWithdrawn(SharpLinkNode node, Type contract)
    {
        try { ModuleProxy(node.Peers.GetEndpoint("test"), contract); }
        catch (TargetInvocationException error) when (error.InnerException is RpcChangeException { Code: RpcChangeCode.NotFound })
        {
            return;
        }
        throw new InvalidOperationException($"Withdrawn contract '{contract}' still creates proxies.");
    }

    private static async Task CheckModuleCollected(WeakReference weak)
    {
        for (var attempt = 0; attempt < 30 && weak.IsAlive; ++attempt)
        {
            await Task.Delay(20);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
        Check(!weak.IsAlive, "A surviving owner retained a withdrawn collectible module.");
    }

    [Test, NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task StaticGroupUsesItsSeparateContractManifestBeforeAndAfterStart(bool startFirst)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        using var load = new ModuleLoadContext();
        var contracts = load.LoadFixture("AotContracts");
        var services = load.LoadFixture("AotServices");
        var contract = contracts.GetType("SharpLink.AotContracts.IReferencedAssemblyService", true)!;
        var manifest = InitializedManifest(contracts);
        var pipe = $"module-static-{Guid.NewGuid():N}";
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe)
            .ListenPipe("other", pipe + "-other").AllowAnonymous("api", "other")
            .UseGeneratedManifests([InitializedManifest(services), manifest]).Build();
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("hub", pipe)
            .DialPipe("other", pipe + "-other").AllowAnonymous("hub", "other")
            .UseGeneratedManifests([manifest]).Build();
        if (startFirst) await server.StartAsync(ct);
        await using var imported = startFirst ? await server.ImportModuleAsync(contracts, ct) : null;
        await using var group = await server.CreateServiceAsync(services, Expose.On("api"), ct);
        if (!startFirst) await server.StartAsync(ct);
        await client.StartAsync(ct);
        var session = await client.ConnectAsync("hub", ct);
        var proxy = ModuleProxy(session, contract);
        var hidden = ModuleProxy(await client.ConnectAsync("other", ct), contract);
        var descriptor = client.ResolveContract(contract).Contract;
        var view = new ContractView(descriptor.ContractId, default, descriptor.Methods);
        async Task<BoundRoutes> Invoke(BoundRoutes? previous = null)
        {
            // A local retirement receipt does not acknowledge remote invalidation.
            // Never replay a business call racing a retired route.
            while (previous is { Retired: false }) await Task.Delay(1, ct);
            var call = (ValueTask<string>)contract.GetMethod("IdentifyAsync")!.Invoke(proxy, null)!;
            Check(await call.AsTask().WaitAsync(ct) == "internal-referenced-service", "Cross-assembly RPC failed.");
            await ExpectAsync<SharpLinkException>(
                () => ((ValueTask<string>)contract.GetMethod("IdentifyAsync")!.Invoke(hidden, null)!).AsTask().WaitAsync(ct),
                error => error.Code == SharpLinkErrorCode.NotFound);
            var current = await session.Bind(view).WaitAsync(ct);
            Check(!current.Retired && previous != current, "The proxy did not bind the current generation.");
            return current;
        }
        var first = await Invoke();
        var initial = group.Primary;
        var duplicate = await server.TryCreateServiceAsync(services, Expose.On("api"), ct);
        var stale = await group.TryReplaceServiceAsync(services, 0, ct);
        Check(duplicate.Code == RpcChangeCode.AlreadyExists && stale.Code == RpcChangeCode.Conflict &&
            group.Revision == 1 && group.Primary == initial && initial.Values.Single().Manifest == manifest,
            "Rejected publication changed the registration or lost the explicit static manifest.");
        var change = await group.ReplaceServiceAsync(services, 1, ct);
        await change.Retirement.WaitAsync(ct);
        var second = await Invoke(first);
        var stage = await group.StageServiceAsync(services, 2, ct);
        var staged = await Invoke(second);
        var promoted = await stage.PromoteAsync(3, ct);
        await promoted.Retirement.WaitAsync(ct);
        Check(group.Revision == 4 && group.Primary.Values.Single().Manifest == manifest,
            "Promotion switched the static contract owner.");
        await Invoke(staged);
    }

    [Test, NotInParallel]
    public async Task ConflictOnLastGroupServiceDoesNotPublishAnyEarlierMember()
    {
        using var load = new ModuleLoadContext();
        load.LoadFixture("AotContracts");
        var plugin = load.LoadFixture("AotSmoke");
        var services = InitializedManifest(plugin).Services;
        Check(services.Count > 1, "The probe needs a group with multiple real services.");
        await using var node = SharpLinkNode.CreateBuilder().Gateway("api").AllowAnonymous("api").Build();
        await using var module = await node.ImportModuleAsync(plugin);
        await using var blocker = await Install(services[^1]);
        var rejected = await node.TryCreateServiceAsync(plugin, Expose.On("api"));
        Check(rejected.Code == RpcChangeCode.AlreadyExists && blocker.Revision == 1, "Conflict replaced the existing owner.");
        foreach (var descriptor in services.SkipLast(1))
        {
            await using var earlier = await Install(descriptor);
            Check(earlier.Revision == 1, "Rejected group occupied an earlier contract.");
        }
        await blocker.DisposeAsync();
        await using var group = await node.CreateServiceAsync(plugin, Expose.On("api"));
        Check(group.Primary.Count == services.Count, "Retry installed an incomplete group.");

        Task<RpcRegistration> Install(SharpLinkGeneratedServiceDescriptor descriptor)
            => (Task<RpcRegistration>)typeof(NodeV5Tests).GetMethod(nameof(InstallMember), BindingFlags.Static |
                BindingFlags.NonPublic)!.MakeGenericMethod(descriptor.ContractType)
                .Invoke(null, [node, Activator.CreateInstance(descriptor.ImplementationType)])!;
    }

    private static async Task<RpcRegistration> InstallMember<T>(SharpLinkNode node, T instance) where T : class, IService
        => await node.CreateServiceAsync(instance, Expose.On("api"));

    [Test, NotInParallel]
    public async Task SharedRuntimeDoesNotFreezeAlreadyInitializedCollectibleManifests()
    {
        ModuleLoadContext? load = new();
        var weak = new WeakReference(load);
        try
        {
            PreloadModule(load);
            using var runtime = new SharpLinkRuntimeContextBuilder().Build();
            await using var first = SharpLinkNode.CreateBuilder().UseRuntimeContext(runtime).Build();
            await using var second = SharpLinkNode.CreateBuilder().UseRuntimeContext(runtime).Build();
            await ExercisePreloadedModule(first, second, load);
            load.Dispose();
            load = null;
            await CheckModuleCollected(weak);
            GC.KeepAlive(first);
            GC.KeepAlive(second);
            GC.KeepAlive(runtime);
        }
        finally { load?.Dispose(); }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void PreloadModule(ModuleLoadContext load)
    {
        InitializedManifest(load.LoadFixture("AotContracts"));
        InitializedManifest(load.LoadFixture("AotSmoke"));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task ExercisePreloadedModule(SharpLinkNode first, SharpLinkNode second, ModuleLoadContext load)
    {
        var plugin = load.Assemblies.Single(item => item.GetName().Name == "SharpLink.AotSmoke");
        var contract = plugin.GetType("SharpLink.AotSmoke.IConcreteCodecEvidenceRpc", true)!;
        var payload = plugin.GetType("SharpLink.AotSmoke.ConcreteCodecSmallPayload", true)!;
        await using var left = await first.ImportModuleAsync(plugin);
        await using var right = await second.ImportModuleAsync(plugin);
        var transfer = typeof(NodeV5Tests).GetMethod(nameof(TransferModuleDto), BindingFlags.Static | BindingFlags.NonPublic)!;
        await (Task)transfer.MakeGenericMethod(payload).Invoke(null, [first, second, contract, left])!;
        CheckProxyWithdrawn(first, contract);
        await right.DisposeAsync();
        CheckProxyWithdrawn(second, contract);
        Check(left.Usage == default && right.Usage == default &&
            !first.RuntimeContext.GetSharedPlan().GeneratedManifests.Any(item => item.OwnerAssembly == plugin) &&
            !first.RuntimeContext.CreateGeneratedCodecSnapshot().ContainsKey(payload), "The shared runtime pinned plugin assets.");
    }

    private static async Task TransferModuleDto<T>(SharpLinkNode first, SharpLinkNode second, Type contract, RpcModule left)
        where T : new()
    {
        var value = new T();
        var field = typeof(T).GetProperty("Value")!;
        field.SetValue(value, 42);
        var writer = new ArrayBufferWriter<byte>();
        first.ResolveContract(contract).Provider.GetCodec<T>().Serialize(value, writer);
        await left.DisposeAsync();
        var decoded = second.ResolveContract(contract).Provider.GetCodec<T>().Deserialize(new ReadOnlySequence<byte>(writer.WrittenMemory));
        Check((int)field.GetValue(decoded)! == 42, "Withdrawing the sender broke the surviving decoder.");
    }

    [Test, NotInParallel]
    public async Task ProviderImportedAfterConsumerKeepsOnlyItsOwnCollectibleGraph()
    {
        await using var node = SharpLinkNode.CreateBuilder().Build();
        using var load = new ModuleLoadContext();
        var provider = load.LoadFixture("AotContracts");
        var (lease, weak) = await ImportProviderLast(node, provider);
        await using var owner = lease;
        await CheckModuleCollected(weak);
        var type = provider.GetType("SharpLink.AotContracts.ISecondAotService", true)!;
        Check(type.IsInstanceOfType(ModuleProxy(node.Peers.GetEndpoint("test"), type)) &&
            owner.Usage == new RpcModuleUsage(1, 0, 0, 0), "Consumer retirement revoked the provider.");
        await owner.DisposeAsync();
        CheckProxyWithdrawn(node, type);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<(RpcModule Owner, WeakReference Consumer)> ImportProviderLast(SharpLinkNode node, Assembly provider)
    {
        using var load = new ModuleLoadContext(provider);
        var consumer = load.LoadFixture("AotSmoke");
        var local = consumer.GetType("SharpLink.AotSmoke.IAotService", true)!;
        var shared = provider.GetType("SharpLink.AotContracts.ISecondAotService", true)!;
        await using var imported = await node.ImportModuleAsync(consumer);
        var peer = node.Peers.GetEndpoint("test");
        Check(local.IsInstanceOfType(ModuleProxy(peer, local)), "Missing consumer contract.");
        node.ResolveContract(shared, out var throughConsumer);
        throughConsumer?.Release();
        var owner = await node.ImportModuleAsync(provider);
        Check(owner.Assets == throughConsumer && owner.Usage == new RpcModuleUsage(1, 1, 0, 0) &&
            imported.Usage == new RpcModuleUsage(1, 0, 0, 0), "Provider import reused the consumer or duplicated its dependency.");
        await imported.DisposeAsync();
        CheckProxyWithdrawn(node, local);
        using var pinned = node.PinModule(throughConsumer);
        Check(imported.Usage == default && owner.Usage == new RpcModuleUsage(1, 0, 0, 1),
            "The provider operation still held the consumer.");
        return (owner, new WeakReference(load));
    }

    [Test, NotInParallel]
    public async Task TwoPluginsUseTheSameContractOwnerAndIgnoreItsSameNameTwin()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        using var load = new ModuleLoadContext();
        using var other = new ModuleLoadContext();
        var contracts = load.LoadFixture("AotContracts");
        var twin = other.LoadFixture("AotContracts");
        using var pluginA = new ModuleLoadContext(contracts);
        using var pluginB = new ModuleLoadContext(contracts);
        var first = pluginA.LoadFixture("AotSmoke");
        var second = pluginB.LoadFixture("AotServices");
        var pipe = $"module-shared-{Guid.NewGuid():N}";
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api").Build();
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("hub", pipe).AllowAnonymous("hub").Build();
        await using var decoy = await server.ImportModuleAsync(twin, ct);
        await using var owner = await server.ImportModuleAsync(contracts, ct);
        await using var caller = await client.ImportModuleAsync(contracts, ct);
        await using var a = await server.CreateServiceAsync(first, Expose.On("api"), ct);
        await using var b = await server.CreateServiceAsync(second, Expose.On("api"), ct);
        var multiply = contracts.GetType("SharpLink.AotContracts.ISecondAotService", true)!;
        var identify = contracts.GetType("SharpLink.AotContracts.IReferencedAssemblyService", true)!;
        Check(twin.FullName == contracts.FullName && decoy.Usage == new RpcModuleUsage(1, 0, 0, 0) &&
            owner.Usage == new RpcModuleUsage(1, 2, 0, 0) && b.Primary.Values.Single().Contract.ContractType == identify,
            "The plugins did not share the exact referenced generation.");
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var session = await client.ConnectAsync("hub", ct);
        var times = ModuleProxy(session, multiply);
        var echo = ModuleProxy(session, identify);
        var product = (ValueTask<int>)multiply.GetMethod("MultiplyAsync")!.Invoke(times, [21])!;
        Check(await product.AsTask().WaitAsync(ct) == 42, "First plugin did not serve the shared contract.");
        await Identify();
        var removed = await a.RemoveServiceAsync(cancellationToken: ct);
        await removed.Retirement.WaitAsync(ct);
        await owner.DisposeAsync();
        CheckProxyWithdrawn(server, identify);
        Check(owner.Usage == new RpcModuleUsage(0, 1, 0, 0), "Removal dropped the other plugin's lease.");
        await Identify();
        await (await b.RemoveServiceAsync(cancellationToken: ct)).Retirement.WaitAsync(ct);
        Check(owner.Usage == default && decoy.ReferenceCount == 1, "Final removal lost the exact generation.");

        async Task Identify()
        {
            var call = (ValueTask<string>)identify.GetMethod("IdentifyAsync")!.Invoke(echo, null)!;
            Check(await call.AsTask().WaitAsync(ct) == "internal-referenced-service", "Second plugin lost its contract.");
        }
    }

    [Test, NotInParallel]
    public async Task RetiredModuleKeepsContractUntilStreamEnumeratorFinishesDisposal()
    {
        // Keep both observers and their captured data alive across shutdown and collection.
        // Initialize before registration. The first ShouldListenTo callback can run
        // while the static source is still being constructed in an isolated test.
        var activitySource = NodeTelemetry.ActivitySource;
        var spans = new ConcurrentBag<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source == activitySource,
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = spans.Add
        };
        ActivitySource.AddActivityListener(listener);
        // Hold the deferred measurement across node disposal and collection. Its
        // execution context must not root the module that published the removal.
        var publisher = new AsyncLocal<Type?>();
        var measuring = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var measured = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        var measurements = new ConcurrentBag<(string Name, double Value, KeyValuePair<string, object?>[] Tags)>();
        using var meter = new MeterListener();
        meter.InstrumentPublished = static (instrument, owner) =>
        {
            if (instrument.Meter.Name == "SharpLink" && instrument.Name is "rpc.calls" or "rpc.attempts"
                or "rpc.duration" or "rpc.active.leases" or "rpc.retirement.duration")
                owner.EnableMeasurementEvents(instrument);
        };
        meter.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
            measurements.Add((instrument.Name, value, tags.ToArray())));
        meter.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
        {
            measurements.Add((instrument.Name, value, tags.ToArray()));
            if (instrument.Name != "rpc.retirement.duration") return;
            measuring.TrySetResult();
            measured.TrySetResult(resume.Wait(TimeSpan.FromSeconds(20)) && publisher.Value == null);
        });
        meter.Start();
        try
        {
            var weak = await RetireObservedStreamAsync(publisher, measuring.Task);
            await CheckModuleCollected(weak);
            Check(!measured.Task.IsCompleted, "The retirement observer exited before module collection.");
        }
        finally { resume.Set(); }
        Check(await measured.Task.WaitAsync(TimeSpan.FromSeconds(5)), "The observer inherited the publishing module.");
        Check(spans.Count == 3 &&
            spans.Any(a => a.OperationName == "rpc.attempt" && a.Kind == ActivityKind.Client) &&
            spans.Any(a => a.OperationName == "rpc.call" && a.Kind == ActivityKind.Client) &&
            spans.Any(a => a.OperationName == "rpc.call" && a.Kind == ActivityKind.Server) &&
            measurements.Count == 8 &&
            measurements.Count(m => m.Name == "rpc.calls") == 2 &&
            measurements.Count(m => m.Name == "rpc.attempts") == 1 &&
            measurements.Count(m => m.Name == "rpc.duration") == 2 &&
            measurements.Count(m => m.Name == "rpc.retirement.duration" && m.Tags.Length == 0) == 1 &&
            measurements.Where(m => m.Name == "rpc.active.leases").Select(m => m.Value).Order().SequenceEqual([-1d, 1d]),
            $"Unexpected stream telemetry: {spans.Count} spans and {string.Join(", ", measurements.Select(m => m.Name))}.");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference> RetireObservedStreamAsync(AsyncLocal<Type?> publisher, Task measuring)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        using var load = new ModuleLoadContext();
        var directory = BuildPaths.Output("SharpLink.DynamicServices");
        var contracts = load.LoadFromAssemblyPath(Path.Combine(directory, "SharpLink.DynamicPlugin.Contracts.dll"));
        var services = load.LoadFromAssemblyPath(Path.Combine(directory, "SharpLink.DynamicPlugin.Services.dll"));
        var type = contracts.GetType("SharpLink.DynamicPlugin.IDynamicPluginService", true)!;
        var control = services.GetType("SharpLink.DynamicPlugin.DynamicPluginService", true)!;
        var pipe = $"module-tail-{Guid.NewGuid():N}";
        await using var provider = new ServiceCollection().AddSingleton(TimeProvider.System).BuildServiceProvider();
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api")
            .UseServiceProvider(provider).Build();
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("hub", pipe).AllowAnonymous("hub").Build();
        await using var dependency = await server.ImportModuleAsync(contracts, ct);
        await using var implementation = await server.ImportModuleAsync(services, ct);
        await using var caller = await client.ImportModuleAsync(contracts, ct);
        await using var group = await server.CreateServiceAsync(services, Expose.On("api"), ct);
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var proxy = ModuleProxy(await client.ConnectAsync("hub", ct), type);
        control.GetMethod("HoldServerOutputResource")!.Invoke(null, null);
        var stream = (IAsyncEnumerable<int>)type.GetMethod("ServerStreamAsync")!.Invoke(proxy, [3, ct])!;
        await using var reader = stream.GetAsyncEnumerator(ct);
        ChangeReceipt removal;
        try
        {
            Check(await reader.MoveNextAsync() && reader.Current == 0, "Initial stream item missing.");
            await implementation.DisposeAsync();
            await dependency.DisposeAsync();
            publisher.Value = control;
            try { removal = await group.RemoveServiceAsync(cancellationToken: ct); }
            finally { publisher.Value = null; }
            var closing = reader.DisposeAsync().AsTask();
            await ((Task)control.GetProperty("ServerOutputCleanupStarted")!.GetValue(null)!).WaitAsync(ct);
            await server.StopAsync(TimeSpan.Zero, ct);
            Check(server.State == NodeState.Stopped && !measuring.IsCompleted &&
                !removal.Retirement.ReferencesReleased && removal.Retirement.RemainingStreams == 1 &&
                implementation.Usage.Services > 0 && dependency.Usage == new RpcModuleUsage(0, 1, 0, 0),
                "Service and dependency must survive the physical tail.");
            control.GetMethod("FinishServerOutputCleanup")!.Invoke(null, null);
            await closing.WaitAsync(ct);
        }
        finally { control.GetMethod("FinishServerOutputCleanup")!.Invoke(null, null); }
        await removal.Retirement.WaitAsync(ct);
        await measuring.WaitAsync(ct);
        Check(implementation.Usage == default && dependency.Usage == default &&
            (int)control.GetProperty("ServerOutputCleanupCount")!.GetValue(null)! == 1 &&
            (int)control.GetProperty("Disposed")!.GetValue(null)! == 1,
            "The physical tail did not release its module, dependency and service exactly once.");
        return new WeakReference(load);
    }

    [Test, NotInParallel]
    public async Task GroupOverrideRebindsOnlyItsContractAndCompetesWithWholeRemoval()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        using var load = new ModuleLoadContext();
        var directory = BuildPaths.Output("SharpLink.DynamicServices");
        var contracts = load.LoadFromAssemblyPath(Path.Combine(directory, "SharpLink.DynamicPlugin.Contracts.dll"));
        var services = load.LoadFromAssemblyPath(Path.Combine(directory, "SharpLink.DynamicPlugin.Services.dll"));
        using var replacement = new ModuleLoadContext(contracts);
        var next = replacement.LoadFromAssemblyPath(services.Location);
        var type = contracts.GetType("SharpLink.DynamicPlugin.IDynamicPluginService", true)!;
        var siblingType = contracts.GetType("SharpLink.DynamicPlugin.IFirstThrowingDisposalService", true)!;
        var before = services.GetType("SharpLink.DynamicPlugin.DynamicPluginService", true)!;
        var after = next.GetType(before.FullName!, true)!;
        await using var external = (IAsyncDisposable)Activator.CreateInstance(after, TimeProvider.System)!;
        await using var competitor = (IAsyncDisposable)Activator.CreateInstance(after, TimeProvider.System)!;
        var pipe = $"module-route-{Guid.NewGuid():N}";
        await using var provider = new ServiceCollection().AddSingleton(TimeProvider.System).BuildServiceProvider();
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api")
            .UseServiceProvider(provider).Build();
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("hub", pipe).AllowAnonymous("hub").Build();
        await using var caller = await client.ImportModuleAsync(contracts, ct);
        await using var group = await server.CreateServiceAsync(services, Expose.On("api"), ct);
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var session = await client.ConnectAsync("hub", ct);
        var proxy = ModuleProxy(session, type);
        var sibling = ModuleProxy(session, siblingType);
        Task<BoundRoutes> Bind(Type target)
        {
            var (contract, _) = client.ResolveContract(target);
            return session.Bind(new(contract.ContractId, default, contract.Methods));
        }
        async Task Touch()
        {
            var call = (ValueTask<int>)siblingType.GetMethod("TouchAsync")!.Invoke(sibling, [32, ct])!;
            Check(await call == 42, "Sibling service changed during override.");
        }
        var stream = (IAsyncEnumerable<int>)type.GetMethod("ServerStreamAsync")!.Invoke(proxy, [2, ct])!;
        await using var reader = stream.GetAsyncEnumerator(ct);
        Check(await reader.MoveNextAsync() && reader.Current == 0, "No old generation item.");
        await Touch();
        var old = await Bind(type);
        var stable = await Bind(siblingType);
        var replace = typeof(RpcServiceGroup).GetMethods().Single(m =>
            m.Name == nameof(RpcServiceGroup.TryReplaceServiceAsync) && m.IsGenericMethod).MakeGenericMethod(type);
        ValueTask<ChangeResult<ChangeReceipt>> Override(IAsyncDisposable instance, long version)
            => (ValueTask<ChangeResult<ChangeReceipt>>)replace.Invoke(group, [instance, version, ct])!;
        var change = (await Override(external, 1)).Value!;
        while (!old.Retired) await Task.Delay(1, ct);
        await Touch();
        Check(!stable.Retired && ReferenceEquals(stable, await Bind(siblingType)) &&
            change.Retirement.RemainingStreams == 1, "Override invalidated an unrelated route or released the stream.");
        await (ValueTask)type.GetMethod("NotifyAsync")!.Invoke(proxy, [42, ct])!;
        while ((int)after.GetProperty("Notifications")!.GetValue(null)! != 42) await Task.Delay(1, ct);
        Check((int)before.GetProperty("Notifications")!.GetValue(null)! == 0 &&
            await reader.MoveNextAsync() && reader.Current == 1 && !await reader.MoveNextAsync(),
            "New calls and the existing stream did not use their respective generations.");
        await change.Retirement.WaitAsync(ct);
        Check((int)before.GetProperty("Disposed")!.GetValue(null)! == 1, "The old service did not drain once.");

        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var update = Task.Run(async () => { await start.Task; return await Override(competitor, change.Revision); });
        var remove = Task.Run(async () => { await start.Task; return await group.TryRemoveServiceAsync(change.Revision, ct); });
        start.SetResult();
        var results = await Task.WhenAll(update, remove).WaitAsync(ct);
        var winner = results.Single(item => item.Succeeded).Value!;
        Check(results.Count(item => item.Code == RpcChangeCode.Conflict) == 1 && group.LastChange == winner &&
            group.Revision == 3 && (group.Primary.Count == 0) == results[1].Succeeded, "The same group revision committed twice.");
        await winner.Retirement.WaitAsync(ct);
        await group.DisposeAsync();
        Check((int)after.GetProperty("Disposed")!.GetValue(null)! == 0, "The node disposed a borrowed override.");
    }

    [Test, NotInParallel]
    public async Task LateImportsObserveBothImplicitServiceGraphsWithoutGrantingProxyRights()
    {
        using var load = new ModuleLoadContext();
        var contracts = load.LoadFixture("AotContracts");
        using var pluginA = new ModuleLoadContext(contracts);
        using var pluginB = new ModuleLoadContext(contracts);
        var first = pluginA.LoadFixture("AotSmoke");
        var second = pluginB.LoadFixture("AotServices");
        var identify = contracts.GetType("SharpLink.AotContracts.IReferencedAssemblyService", true)!;
        await using var node = SharpLinkNode.CreateBuilder().Gateway("api").AllowAnonymous("api").Build();
        await using var a = await node.CreateServiceAsync(first, Expose.On("api"));
        await using var b = await node.CreateServiceAsync(second, Expose.On("api"));
        CheckProxyWithdrawn(node, identify);
        await using var shared = await node.ImportModuleAsync(contracts);
        await using var implementation = await node.ImportModuleAsync(second);
        Check(shared.Usage == new RpcModuleUsage(1, 2, 0, 0) &&
            implementation.Usage == new RpcModuleUsage(1, 0, 1, 0),
            $"Late imports lost implicit owners: contracts {shared.Usage}, implementation {implementation.Usage}.");
        await shared.DisposeAsync();
        await implementation.DisposeAsync();
        CheckProxyWithdrawn(node, identify);
        await a.DisposeAsync();
        Check(shared.Usage == new RpcModuleUsage(0, 1, 0, 0) && implementation.Usage.Services == 1,
            "The remaining service must still block unloading.");
        using var upgrade = new ModuleLoadContext(contracts);
        var next = upgrade.LoadFixture("AotServices");
        var rollout = await b.StageServiceAsync(next);
        await using var candidate = await node.ImportModuleAsync(next);
        Check(shared.Usage.Dependents == 2 && candidate.Usage.Services == 1,
            "The staged plugin lost its implicit contract or duplicated its own graph.");
        await candidate.DisposeAsync();
        await (await rollout.DiscardAsync()).Retirement.WhenReleased;
        Check(candidate.Usage == default && shared.Usage.Dependents == 1 && implementation.Usage.Services == 1,
            "Discarding the candidate changed the primary plugin's leases.");
        CheckProxyWithdrawn(node, identify);
        await b.DisposeAsync();
        Check(shared.Usage == default && implementation.Usage == default, "Implicit module holders leaked.");
    }

    [Test, NotInParallel]
    [Arguments("withdraw")]
    [Arguments("cancel")]
    [Arguments("stop")]
    public async Task InterruptedGroupUpgradeNeverPublishesThePreparedRevision(string interruption)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        using var load = new ModuleLoadContext();
        var directory = BuildPaths.Output("SharpLink.DynamicServices");
        var contracts = load.LoadFromAssemblyPath(Path.Combine(directory, "SharpLink.DynamicPlugin.Contracts.dll"));
        var services = load.LoadFromAssemblyPath(Path.Combine(directory, "SharpLink.DynamicPlugin.Services.dll"));
        var type = contracts.GetType("SharpLink.DynamicPlugin.IDynamicPluginService", true)!;
        var control = services.GetType("SharpLink.DynamicPlugin.DynamicPluginService", true)!;
        var pipe = $"module-interrupt-{Guid.NewGuid():N}";
        await using var provider = new ServiceCollection().AddSingleton(TimeProvider.System).BuildServiceProvider();
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api")
            .AllowDiscovery("api").UseServiceProvider(provider).Build();
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("hub", pipe).AllowAnonymous("hub").Build();
        await using var caller = await client.ImportModuleAsync(contracts, ct);
        await using var group = await server.CreateServiceAsync(services, Expose.On("api"), ct);
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var session = await client.ConnectAsync("hub", ct);
        var proxy = ModuleProxy(session, type);
        var descriptor = client.ResolveContract(type).Contract;
        var view = new ContractView(descriptor.ContractId, default, descriptor.Methods);
        var binding = await session.Bind(view).WaitAsync(ct);
        var original = new Dictionary<long, ServiceGeneration>(group.Primary);
        var receipt = group.LastChange;
        var incoming = server.Peers.Sessions.Single();
        var catalog = server.Discover(incoming, out var revision);
        await Invoke();
        var candidate = await InterruptPreparedGroupAsync(server, group, descriptor.ContractId, interruption, ct);
        await CheckModuleCollected(candidate);
        if (interruption != "stop")
        {
            var current = server.Discover(incoming, out var after);
            Check(group.Revision == 1 && group.LastChange == receipt && group.Staged == null && group.Rollout == null &&
                group.Primary.Count == original.Count && original.All(item => group.Primary[item.Key] == item.Value) &&
                after == revision && current.Count == catalog.Count && current.Count == original.Count &&
                current.All(entry => entry.Manifest == original[entry.Contract.ContractId].Manifest),
                "A rejected upgrade changed the published revision or part of the catalog.");
            await Invoke();
            Check(!binding.Retired && ReferenceEquals(binding, await session.Bind(view).WaitAsync(ct)),
                "A rejected upgrade invalidated the existing route.");
            await group.DisposeAsync().AsTask().WaitAsync(ct);
        }
        else Check(server.State == NodeState.Stopped && server.Fault == null, "Stop failed during preparation.");

        Check(group.Revision == 2 && group.Removed == group.LastChange && group.LastChange.Retirement.ReferencesReleased &&
            original.Values.All(generation => generation.Assets.Usage == default) &&
            (int)control.GetProperty("Disposed")!.GetValue(null)! == 1,
            "The original group was displaced or did not retire exactly once.");

        async Task Invoke()
        {
            var call = (ValueTask<int>)type.GetMethod("UnaryAsync")!.Invoke(proxy, [41, ct])!;
            Check(await call.AsTask().WaitAsync(ct) == 42, "The original group could not serve its bound route.");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference> InterruptPreparedGroupAsync(SharpLinkNode node, RpcServiceGroup group,
        long contractId, string interruption, CancellationToken ct)
    {
        using var load = new ModuleLoadContext();
        var directory = BuildPaths.Output("SharpLink.ReplacementServices");
        var contracts = load.LoadFromAssemblyPath(Path.Combine(directory, "SharpLink.DynamicPlugin.Contracts.dll"));
        var services = load.LoadFromAssemblyPath(Path.Combine(directory, "SharpLink.DynamicPlugin.Services.dll"));
        await using var dependency = await node.ImportModuleAsync(contracts, ct);
        using var cancel = new CancellationTokenSource();
        using var resume = new ManualResetEventSlim();
        var ready = new TaskCompletionSource<Dictionary<long, ServiceGeneration>>(TaskCreationOptions.RunContinuationsAsynchronously);
        // Use the same preparation and commit as ReplaceServiceAsync. Pause only
        // after every candidate generation has retained its private graph.
        var update = Task.Run(() => node.Change(group, 1, () =>
        {
            var next = node.Group(services);
            ready.SetResult(next);
            resume.Wait(ct);
            return next;
        }, cancel.Token));
        if (await Task.WhenAny(ready.Task, update).WaitAsync(ct) == update) await update;
        var candidate = await ready.Task.WaitAsync(ct);
        Task? disposal = null;
        try
        {
            var next = candidate[contractId];
            Check(candidate.Count > 1 && next.Manifest.RpcAssemblyHash != group.Primary[contractId].Manifest.RpcAssemblyHash &&
                next.Assets.Items[contracts] == dependency.Assets && dependency.Usage == new RpcModuleUsage(1, 1, 0, 0) &&
                next.Assets.Usage == new RpcModuleUsage(0, 0, candidate.Count, 0),
                "The replacement did not prepare a distinct revision with its own dependency.");
            if (interruption == "withdraw")
            {
                await dependency.DisposeAsync();
                Check(dependency.Usage == new RpcModuleUsage(0, 1, 0, 0), "Withdrawal lost the prepared group's lease.");
            }
            else if (interruption == "cancel") cancel.Cancel();
            else
            {
                var stopped = node.StopAsync(TimeSpan.FromSeconds(10), ct);
                var joined = node.StopAsync(TimeSpan.Zero, ct);
                disposal = Task.WhenAll(node.DisposeAsync().AsTask(), node.DisposeAsync().AsTask());
                await Task.WhenAll(stopped, joined).WaitAsync(ct);
                Check(!disposal.IsCompleted && group.Revision == 2 && group.Removed == group.LastChange &&
                    dependency.Usage == new RpcModuleUsage(1, 1, 0, 0),
                    "Disposal released a prepared replacement before the writer left.");
            }
        }
        finally { resume.Set(); }

        if (interruption == "cancel")
            await ExpectAsync<OperationCanceledException>(() => update.WaitAsync(ct), e => e.CancellationToken == cancel.Token);
        else
            await ExpectAsync<RpcChangeException>(() => update.WaitAsync(ct),
                e => e.Code == (interruption == "stop" ? RpcChangeCode.InvalidState : RpcChangeCode.Conflict));
        if (disposal != null) await disposal.WaitAsync(ct);
        else
        {
            await Task.WhenAll(candidate.Values.Select(item => item.Drain.Completion.Task)).WaitAsync(ct);
            if (interruption == "cancel")
                Check(dependency.Usage == new RpcModuleUsage(1, 0, 0, 0), "Cancellation revoked the explicit import.");
            await dependency.DisposeAsync();
            CheckProxyWithdrawn(node, candidate[contractId].Contract.ContractType);
        }
        Check(dependency.Usage == default && candidate.Values.All(item => item.Drain.Completion.Task.IsCompletedSuccessfully &&
            item.Assets.Usage == default && item.Assets.Items.Count == 0),
            "Rejected generations retained their implementation or contract owner.");
        return new WeakReference(load);
    }
}
