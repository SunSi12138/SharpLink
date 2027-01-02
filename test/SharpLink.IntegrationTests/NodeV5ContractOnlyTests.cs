namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test, NotInParallel]
    public async Task ContractOnlyAssemblyCannotCreateOrDisplaceAServiceGroup()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        using var load = new ModuleLoadContext();
        var contracts = load.LoadFixture("AotContracts");
        var services = load.LoadFixture("AotServices");
        var expose = Expose.On("api");
        await using var node = SharpLinkNode.CreateBuilder().Gateway("api").AllowAnonymous("api").Build();

        await ExpectAsync<RpcChangeException>(() => node.CreateServiceAsync(contracts, expose, ct).AsTask(),
            error => error.Code == RpcChangeCode.NoServices);
        CheckModuleOwners(node);
        await using var imported = await node.ImportModuleAsync(contracts, ct);
        var graph = imported.Assets!;
        await node.StartAsync(ct);
        var create = await node.TryCreateServiceAsync(contracts, expose, ct);
        Check(create.Value == null && create.Code == RpcChangeCode.NoServices,
            "An explicit contract import changed the result of service publication.");
        CheckModuleOwners(node, imported);
        CheckModuleGraph(graph, 1);

        await using var group = await node.CreateServiceAsync(services, expose, ct);
        var receipt = group.LastChange;
        var (id, original) = group.Primary.Single();
        CheckModuleGraph(graph, 1, 1);
        var replace = await group.TryReplaceServiceAsync(contracts, receipt.RevisionStamp, ct);
        var stage = await group.TryStageServiceAsync(contracts, receipt.RevisionStamp, ct);
        Check(replace.Value == null && replace.Code == RpcChangeCode.NoServices &&
            stage.Value == null && stage.Code == RpcChangeCode.NoServices,
            "An empty service manifest was accepted as a replacement or rollout.");
        Check(group.RevisionStamp == receipt.RevisionStamp && ReferenceEquals(group.LastChange, receipt) &&
            group.Primary.Count == 1 && group.Primary[id] == original && group.Staged == null && group.Rollout == null &&
            ModuleDirectory(node).Count == 1 && ModuleDirectory(node)[id] == group &&
            ReferenceEquals(ModuleHistory(node).Single(), receipt),
            "A rejected contract-only update changed the live service or its publication history.");
        CheckModuleGraph(graph, 1, 1);
        await group.DisposeAsync();
        CheckModuleGraph(graph, 1);
        await imported.DisposeAsync();
        CheckModuleGraph(graph, 0);
    }
}
