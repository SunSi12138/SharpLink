using System.Reflection;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test, NotInParallel]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task TypedPublicationKeepsItsOwnContractAfterExplicitImportEnds(bool stage, bool factory)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var load = new ModuleLoadContext();
        var contracts = load.LoadFixture("AotContracts");
        var services = load.LoadFixture("AotServices");
        var contract = contracts.GetType("SharpLink.AotContracts.IReferencedAssemblyService", true)!;
        var implementation = services.GetType("SharpLink.AotServices.ReferencedAssemblyService", true)!;
        var verify = typeof(NodeV5Tests).GetMethod(nameof(UpdateImportedSingle), BindingFlags.Static | BindingFlags.NonPublic)!;
        await (Task)verify.MakeGenericMethod(contract).Invoke(null, [implementation, stage, factory, timeout.Token])!;
    }

    private static async Task UpdateImportedSingle<T>(Type implementation, bool stage, bool factory, CancellationToken ct)
        where T : class, IService
    {
        T Create() => (T)Activator.CreateInstance(implementation)!;
        var pipe = $"module-single-{Guid.NewGuid():N}";
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api")
            .UseGeneratedManifests([]).Build();
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("hub", pipe).AllowAnonymous("hub")
            .UseGeneratedManifests([]).Build();
        await using var caller = await client.ImportModuleAsync(typeof(T).Assembly, ct);
        await using var imported = await server.ImportModuleAsync(typeof(T).Assembly, ct);
        await using var owner = await server.CreateServiceAsync<T>(Create(), Expose.On("api"), ct);
        var initial = owner.RevisionStamp;
        var graph = owner.Primary.Values.Single().Assets;
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var session = await client.ConnectAsync("hub", ct);
        var proxy = session.GetProxy<T>();
        await imported.DisposeAsync();
        CheckProxyWithdrawn(server, typeof(T));
        Check(imported.Usage == new RpcModuleUsage(0, 0, 1, 0), "The publication lost its contract import.");
        await Call();
        var contract = client.ResolveContract(typeof(T)).Contract;
        var bound = await session.Bind(new(contract.ContractId, default, contract.Methods)).WaitAsync(ct);

        ChangeReceipt change;
        if (stage)
        {
            var rollout = factory
                ? await owner.StageServiceAsync(_ => Create(), RpcLifetime.Singleton, initial, ct)
                : await owner.StageServiceAsync(Create(), initial, ct);
            Check(imported.Usage.Services == 2 && ReferenceEquals(graph, owner.Staged!.Values.Single().Assets),
                "The candidate did not retain the active registration's contract graph.");
            change = await rollout.PromoteAsync(rollout.RevisionStamp, ct);
        }
        else
        {
            change = factory
                ? await owner.ReplaceServiceAsync(_ => Create(), RpcLifetime.Singleton, initial, ct)
                : await owner.ReplaceServiceAsync(Create(), initial, ct);
        }
        await change.Retirement.WaitAsync(ct);
        Check(owner.LastChange == change && imported.Usage == new RpcModuleUsage(0, 0, 1, 0) &&
            ReferenceEquals(graph, owner.Primary.Values.Single().Assets), "The new primary lost the original graph.");
        Check((await owner.TryReplaceServiceAsync(Create(), initial, ct)).Code == RpcChangeCode.Conflict,
            "A stale owner version was accepted after a service change.");
        CheckProxyWithdrawn(server, typeof(T));
        // Local retirement does not acknowledge delivery of the invalidation
        // frame to the client. Ensure the original route was actually revoked.
        while (!bound.Retired) await Task.Delay(1, ct);
        await Call();
        await owner.DisposeAsync();
        Check(imported.Usage == default, "The last publication leaked a contract lease.");
        var fresh = await server.TryCreateServiceAsync<T>(Create(), Expose.On("api"), ct);
        Check(fresh.Code == RpcChangeCode.NotFound, "A new registration borrowed the removed owner's private graph.");

        async Task Call()
        {
            var operation = (ValueTask<string>)typeof(T).GetMethod("IdentifyAsync")!.Invoke(proxy, null)!;
            Check(await operation.AsTask().WaitAsync(ct) == "internal-referenced-service", "The typed plugin did not respond.");
        }
    }

    [Test]
    public async Task RemovedServiceStillValidatesFactoryLifetimeBeforeReportingAConflict()
    {
        await using var node = SharpLinkNode.CreateBuilder().Gateway("api").AllowAnonymous("api").Build();
        await using var service = await node.CreateServiceAsync<INodeV5Counter>(new Counter(1), Expose.On("api"));
        var stamp = service.RevisionStamp;
        await service.DisposeAsync();
        var invalid = (RpcLifetime)12345;
        await ExpectAsync<ArgumentOutOfRangeException>(
            () => service.TryReplaceServiceAsync(_ => new Counter(2), invalid, stamp.Revision).AsTask(),
            error => error.ParamName == "lifetime");
        await ExpectAsync<ArgumentOutOfRangeException>(
            () => service.StageServiceAsync(_ => new Counter(3), invalid, stamp.Revision).AsTask(),
            error => error.ParamName == "lifetime");
        await ExpectAsync<ArgumentOutOfRangeException>(
            () => service.TryStageServiceAsync(_ => new Counter(4), invalid, stamp).AsTask(),
            error => error.ParamName == "lifetime");
        Check((await service.TryReplaceServiceAsync(_ => new Counter(5), RpcLifetime.Singleton,
            stamp.Revision)).Code == RpcChangeCode.Conflict, "Removal did not invalidate the numeric condition.");
    }
}
