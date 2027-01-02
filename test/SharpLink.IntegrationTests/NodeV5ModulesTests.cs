using System.Runtime.Loader;
using Microsoft.Extensions.DependencyInjection;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    [NotInParallel]
    public async Task DynamicCodecGraphHasIndependentReferencesAndDoesNotEscapeIntoTheSharedRuntime()
    {
        using var runtime = new SharpLinkRuntimeContextBuilder().Build();
        await using var first = SharpLinkNode.CreateBuilder().UseRuntimeContext(runtime).Build();
        await using var second = SharpLinkNode.CreateBuilder().UseRuntimeContext(runtime).Build();
        var weak = await ExerciseCodecImports(first, second);
        for (var attempt = 0; attempt < 20 && weak.IsAlive; ++attempt)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            await Task.Delay(20);
        }
        Check(!weak.IsAlive, "A released private codec graph remained rooted by the node.");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference> ExerciseCodecImports(SharpLinkNode first, SharpLinkNode second)
    {
        var directory = BuildPaths.Output("SharpLink.ReferencedCodecConsumer");
        var load = new AssemblyLoadContext("node-v5-codecs", true);
        try
        {
            var provider = load.LoadFromAssemblyPath(Path.Combine(directory, "SharpLink.ReferencedCodecProvider.dll"));
            var consumer = load.LoadFromAssemblyPath(Path.Combine(directory, "SharpLink.ReferencedCodecConsumer.dll"));
            var payload = provider.GetType("SharpLink.ReferencedCodecProvider.Payload", throwOnError: true)!;
            await using var one = await first.ImportModuleAsync(provider);
            await using var two = await first.ImportModuleAsync(provider);
            await using var other = await second.ImportModuleAsync(provider);
            Check(one.ReferenceCount == 2 && other.ReferenceCount == 1, "Node-local module identity lost.");
            await using var dependent = await first.ImportModuleAsync(consumer);
            Check(two.ReferenceCount == 3 && two.Usage == new RpcModuleUsage(2, 1, 0, 0),
                "Dependent did not reserve the exact provider.");
            await one.DisposeAsync();
            await other.DisposeAsync();
            Check(two.ReferenceCount == 2 && one.Usage.UnloadBlocker == RpcChangeCode.InUse &&
                one.Usage.Dependents == 1, "Unrelated release revoked a provider.");
            Check(!first.RuntimeContext.CreateGeneratedCodecSnapshot().ContainsKey(payload), "Dynamic codec escaped into the runtime.");
            await dependent.DisposeAsync();
            Check(two.ReferenceCount == 1, "Consumer retained a dependency after release.");
            await two.DisposeAsync();
            Check(one.Usage.UnloadBlocker == null, "A dropped graph still reports a holder.");
            await using var isolated = await first.ImportModuleAsync(consumer);
            Check(isolated.ReferenceCount == 1, "Cold graph resolution depended on a prior import.");
            return new WeakReference(load);
        }
        finally { load.Unload(); }
    }

    [Test]
    [NotInParallel]
    public async Task ConcurrentImportsShareOneGraphAndReportTheLastDependent()
    {
        await using var node = SharpLinkNode.CreateBuilder().Build();
        var directory = BuildPaths.Output("SharpLink.ReferencedCodecConsumer");
        var load = new AssemblyLoadContext("node-v5-concurrent", true);
        try
        {
            var provider = load.LoadFromAssemblyPath(Path.Combine(directory, "SharpLink.ReferencedCodecProvider.dll"));
            var consumer = load.LoadFromAssemblyPath(Path.Combine(directory, "SharpLink.ReferencedCodecConsumer.dll"));
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var tasks = Enumerable.Range(0, 16).Select(async _ =>
            {
                await start.Task;
                return await node.ImportModuleAsync(provider);
            }).ToArray();
            start.SetResult();
            var leases = await Task.WhenAll(tasks);
            Check(leases.All(item => item.Usage == new RpcModuleUsage(16, 0, 0, 0)), "Duplicate import graphs.");
            await using var dependent = await node.ImportModuleAsync(consumer);
            foreach (var lease in leases) await lease.DisposeAsync();
            Check(leases[0].Usage == new RpcModuleUsage(0, 1, 0, 0) &&
                leases[0].Usage.UnloadBlocker == RpcChangeCode.InUse, "Last importer lost dependent ownership.");
            await dependent.DisposeAsync();
            Check(leases.All(item => item.Usage.UnloadBlocker == null), "Dependent graph leaked.");
        }
        finally { load.Unload(); }
    }

    [Test]
    [NotInParallel]
    public async Task GroupOverrideRetainsImplicitCollectibleContractAndOnlyRotatesTheSelectedService()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        await using var provider = new ServiceCollection().AddSingleton(TimeProvider.System).BuildServiceProvider();
        await using var node = SharpLinkNode.CreateBuilder().Gateway("api").AllowAnonymous("api")
            .UseServiceProvider(provider).Build();
        var load = new AssemblyLoadContext("node-v5-implicit-contract", true);
        try
        {
            var directory = BuildPaths.Output("SharpLink.DynamicServices");
            var contracts = load.LoadFromAssemblyPath(Path.Combine(directory, "SharpLink.DynamicPlugin.Contracts.dll"));
            var services = load.LoadFromAssemblyPath(Path.Combine(directory, "SharpLink.DynamicPlugin.Services.dll"));
            var type = contracts.GetType("SharpLink.DynamicPlugin.IFirstThrowingDisposalService", true)!;
            var implementation = services.GetType("SharpLink.DynamicPlugin.FirstThrowingDisposalService", true)!;
            await using var external = (IAsyncDisposable)Activator.CreateInstance(implementation)!;
            await using var group = await node.CreateServiceAsync(services, Expose.On("api"), ct);
            await node.StartAsync(ct);
            var original = group.Primary;
            var contract = original.Single(pair => pair.Value.Contract.ContractType == type);
            var change = typeof(RpcServiceGroup).GetMethods().Single(m =>
                m.Name == nameof(RpcServiceGroup.ReplaceServiceAsync) && m.IsGenericMethod).MakeGenericMethod(type);
            var receipt = await (ValueTask<ChangeReceipt>)change.Invoke(group, [external, group.Revision, ct])!;
            await receipt.Retirement.WaitAsync(ct);
            Check(receipt.Revision == 2 && receipt.AffectedContracts.SequenceEqual([contract.Key]), "Wrong override revision.");
            Check(original.Count > 1 && original.Where(x => x.Key != contract.Key)
                .All(item => group.Primary[item.Key] == item.Value), "Unrelated service was rotated.");
            var current = group.Primary[contract.Key];
            Check(current != contract.Value && current.Assets == contract.Value.Assets, "Lost the group's private codec graph.");
            await using (var activation = await current.ActivateAsync("test"))
                Check(ReferenceEquals(activation.Instance, external), "The new activation ignored the override.");
            var whole = await group.ReplaceServiceAsync(services, receipt.Revision, ct);
            await whole.Retirement.WaitAsync(ct);
            Check(group.Primary[contract.Key] != current &&
                (int)implementation.GetProperty("Disposed")!.GetValue(null)! == 0, "The group took ownership of an external object.");
        }
        finally { load.Unload(); }
    }

    [Test]
    [NotInParallel]
    public async Task WithdrawalBetweenPreparationAndPublicationRejectsTheWholeServiceGroup()
    {
        await using var provider = new ServiceCollection().AddSingleton(TimeProvider.System).BuildServiceProvider();
        await using var node = SharpLinkNode.CreateBuilder().Gateway("api").AllowAnonymous("api")
            .UseServiceProvider(provider).Build();
        var load = new AssemblyLoadContext("node-v5-dependency-revision", true);
        try
        {
            var directory = BuildPaths.Output("SharpLink.DynamicServices");
            var contracts = load.LoadFromAssemblyPath(Path.Combine(directory, "SharpLink.DynamicPlugin.Contracts.dll"));
            var services = load.LoadFromAssemblyPath(Path.Combine(directory, "SharpLink.DynamicPlugin.Services.dll"));
            await using var dependency = await node.ImportModuleAsync(contracts);
            var owner = new RpcServiceGroup(node, Expose.On("api"));
            await ExpectAsync<RpcChangeException>(() =>
            {
                node.Change(owner, 0, () =>
                {
                    var candidate = node.Group(services);
                    node.DropModule(dependency);
                    return candidate;
                }, default);
                return Task.CompletedTask;
            }, ex => ex.Code == RpcChangeCode.Conflict);
            Check(owner.Revision == 0 && owner.Primary.Count == 0, "A rejected graph published a service.");
            await using var installed = await node.CreateServiceAsync(services, Expose.On("api"));
            Check(installed.Revision == 1, "A rejected group poisoned a later installation.");
        }
        finally { load.Unload(); }
    }

    [Test]
    [NotInParallel]
    public async Task GroupChecksConstructorDependenciesBeforeCreateReplaceOrStage()
    {
        var load = new AssemblyLoadContext("node-v5-activation-dependency", true);
        try
        {
            var directory = BuildPaths.Output("SharpLink.DynamicServices");
            load.LoadFromAssemblyPath(Path.Combine(directory, "SharpLink.DynamicPlugin.Contracts.dll"));
            var assembly = load.LoadFromAssemblyPath(Path.Combine(directory, "SharpLink.DynamicPlugin.Services.dll"));
            await using var empty = new ServiceCollection().BuildServiceProvider();
            foreach (var provider in new IServiceProvider?[] { null, empty })
            {
                var builder = SharpLinkNode.CreateBuilder().Gateway("api").AllowAnonymous("api");
                if (provider != null) builder.UseServiceProvider(provider);
                await using var missing = builder.Build();
                var result = await missing.TryCreateServiceAsync(assembly, Expose.On("api"));
                Check(result.Code == RpcChangeCode.InvalidManifest &&
                    result.Error!.Message.Contains(typeof(TimeProvider).FullName!, StringComparison.Ordinal),
                    "A group with an unavailable dependency was published.");
            }

            var availability = new DependencyProbe();
            await using var node = SharpLinkNode.CreateBuilder().Gateway("api").AllowAnonymous("api")
                .UseServiceProvider(availability).Build();
            var queries = 0;
            availability.OnQuery = () =>
            {
                Check(!NodeChangeGate(node).IsHeldByCurrentThread, "Dependency validation ran under the node gate.");
                ++queries;
            };
            await using var group = await node.CreateServiceAsync(assembly, Expose.On("api"));
            Check(queries > 0, "Group creation skipped dependency validation.");
            await node.StartAsync();
            var original = group.Primary;
            var receipt = group.LastChange;
            availability.Available = false;
            var before = queries;
            var replace = await group.TryReplaceServiceAsync(assembly, group.Revision);
            Check(queries > before, "Group replacement skipped dependency validation.");
            before = queries;
            var stage = await group.TryStageServiceAsync(assembly, group.Revision);
            Check(queries > before, "Group staging skipped dependency validation.");
            Check(replace.Code == RpcChangeCode.InvalidManifest && stage.Code == RpcChangeCode.InvalidManifest &&
                group.Primary == original && group.Staged == null && group.LastChange == receipt && group.Revision == 1,
                "An invalid group changed the current generation or rollout.");
            Check(availability.Resolutions == 0, "Validation materialized a dependency.");
            availability.Available = true;
            before = queries;
            var rollout = await group.StageServiceAsync(assembly, group.Revision);
            Check(queries > before, "The successful stage skipped dependency validation.");
            Check(rollout.Revision == 2 && availability.Resolutions == 0, "A failed stage poisoned the next update.");
            await rollout.DiscardAsync();
        }
        finally { load.Unload(); }
    }

    private sealed class DependencyProbe : IServiceProvider, IServiceProviderIsService
    {
        internal bool Available = true;
        internal int Resolutions;
        internal Action? OnQuery;

        public bool IsService(Type serviceType)
        {
            if (serviceType != typeof(TimeProvider)) return false;
            OnQuery?.Invoke();
            return Available;
        }

        public object? GetService(Type serviceType)
        {
            if (serviceType == typeof(IServiceProviderIsService)) return this;
            if (serviceType != typeof(TimeProvider)) return null;
            ++Resolutions;
            return Available ? TimeProvider.System : null;
        }
    }
}
