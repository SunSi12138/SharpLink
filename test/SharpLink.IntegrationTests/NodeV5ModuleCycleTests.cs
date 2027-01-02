namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test, NotInParallel]
    public async Task ModuleCycleReportsTheClosedPathAndReturnsBorrowedDependencies()
        => await CheckModuleCollected(await RejectModuleCycle());

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference> RejectModuleCycle()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        using var load = new ModuleLoadContext();
        var contracts = load.LoadFixture("AotContracts");
        var services = load.LoadFixture("AotServices");
        var plugin = load.LoadFixture("AotSmoke");
        var contract = contracts.GetType("SharpLink.AotContracts.IReferencedAssemblyService", true)!;
        var pipe = $"module-cycle-{Guid.NewGuid():N}";
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api").Build();
        await using var group = await server.CreateServiceAsync(services, Expose.On("api"), ct);

        // Only the client sees the extra edges. Visit the imported contracts
        // first so rejecting the next branch must unwind an actual borrow.
        RpcModule? observed = null;
        RpcModuleUsage? borrowed = null;
        var root = new ModuleChangeManifest(InitializedManifest(plugin), () => [contracts.FullName!, services.FullName!]);
        var branch = new ModuleChangeManifest(InitializedManifest(services), () =>
        {
            borrowed = observed?.Usage;
            return [contracts.FullName!, plugin.FullName!];
        });
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("hub", pipe).AllowAnonymous("hub")
            .UseGeneratedManifests([root, branch]).Build();
        await using var owner = await client.ImportModuleAsync(contracts, ct);
        observed = owner;
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var proxy = ModuleProxy(await client.ConnectAsync("hub", ct), contract);
        await Invoke();
        CheckModuleGraph(owner.Assets!, 1);
        var path = $"Cyclic module dependency: {plugin.FullName} -> {services.FullName} -> {plugin.FullName}";
        bool IsCycle(RpcChangeException error) => error.Code == RpcChangeCode.InvalidManifest && error.Message == path;

        await ExpectAsync<RpcChangeException>(() => client.ImportModuleAsync(plugin, ct).AsTask(), IsCycle);
        CheckRollback();
        await ExpectAsync<RpcChangeException>(() => client.CreateServiceAsync(plugin, Expose.On("hub"), ct).AsTask(), IsCycle);
        CheckRollback();
        var rejected = await client.TryCreateServiceAsync(plugin, Expose.On("hub"), ct);
        Check(rejected.Value == null && rejected.Error is { } error && IsCycle(error), "TryCreate lost the cycle path.");
        CheckRollback();
        await Invoke();
        await owner.DisposeAsync();
        Check(owner.Usage == default, "The released import still has holders.");
        CheckProxyWithdrawn(client, contract);
        return new WeakReference(load);

        void CheckRollback()
        {
            Check(borrowed == new RpcModuleUsage(1, 1, 0, 0), "The failing branch did not follow the sibling borrow.");
            borrowed = null;
            CheckModuleOwners(client, owner);
            CheckModuleGraph(owner.Assets!, 1);
        }

        async Task Invoke()
        {
            var call = (ValueTask<string>)contract.GetMethod("IdentifyAsync")!.Invoke(proxy, null)!;
            Check(await call.AsTask().WaitAsync(ct) == "internal-referenced-service", "The original proxy failed.");
        }
    }
}
