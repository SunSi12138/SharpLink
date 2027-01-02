namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test, MatrixDataSource, NotInParallel]
    public async Task ModuleDisposalReturnsOnlyItsOwnReference(
        [Matrix("before", "entered", "committed")] string phase,
        [Matrix("stop", "writer")] string interruption)
    {
        using var journal = new ChangeJournal();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        using var load = new ModuleLoadContext();
        var contracts = load.LoadFixture("AotContracts");
        await using var node = SharpLinkNode.CreateBuilder().UseGeneratedManifests([]).Build();
        await node.StartAsync(ct);
        await using var module = await node.ImportModuleAsync(contracts, ct);
        await using var sibling = await node.ImportModuleAsync(contracts, ct);
        var graph = module.Assets!;
        CheckModuleOwners(node, module, sibling);
        CheckModuleGraph(graph, 2);
        RecordModuleUsage("before", graph.Usage);
        Task? stop = null;

        void Interrupt()
        {
            journal.Step("interrupt", new { phase, interruption });
            if (interruption == "stop")
            {
                stop = node.StopAsync(TimeSpan.Zero, ct);
                if (phase != "committed") CheckModuleOwners(node, module, sibling);
            }
            else
            {
                var completed = module.DisposeAsync().AsTask().IsCompletedSuccessfully;
                journal.Step("writerB", new { completed, detached = module.Assets == null });
                Check(completed, "Repeat disposal did not finish.");
                CheckModuleOwners(node, sibling);
                CheckModuleGraph(graph, phase == "committed" ? 2 : 1);
            }
        }

        if (phase == "before")
        {
            Interrupt();
            if (stop != null) await stop;
            await module.DisposeAsync();
        }
        else if (phase == "entered")
        {
            // DropModule has no preparation or callback before taking the gate.
            await AtNodeChangeGate(node, module.DisposeAsync, Interrupt);
        }
        else
        {
            Task? pending = null;
            BeforeModuleReturn(node, graph,
                () => pending = Task.Factory.StartNew(() => module.DisposeAsync().AsTask(),
                    CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap(),
                () => module.Assets == null, () =>
                {
                    CheckModuleOwners(node, sibling);
                    CheckModuleGraph(graph, 2);
                    Interrupt();
                    var completed = pending!.IsCompleted;
                    journal.Step("returnBlocked", new { completed });
                    Check(!completed, "Disposal returned before returning its import.");
                });
            await pending!.WaitAsync(ct);
        }

        journal.Step("writerA", new { module.ReferenceCount, siblingReferences = sibling.ReferenceCount });
        if (stop != null) await stop;
        journal.Step("settled", new { node.State });
        await module.DisposeAsync();
        CheckModuleOwners(node, sibling);
        CheckModuleGraph(graph, 1);
        RecordModuleUsage("retained", graph.Usage);
        Check(module.ReferenceCount == 0 && module.Usage == sibling.Usage &&
            sibling.Assets == graph && sibling.ReferenceCount == 1, "Disposal revoked a sibling import.");
        await node.DisposeAsync().AsTask().WaitAsync(ct);
        await sibling.DisposeAsync();
        CheckModuleOwners(node);
        CheckModuleGraph(graph, 0);
        Check(sibling.ReferenceCount == 0 && module.Usage == default, "Node disposal left an import behind.");
        RecordModuleUsage("after", graph.Usage);
    }
}
