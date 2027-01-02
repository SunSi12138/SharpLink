namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test, NotInParallel]
    [Arguments("before", "stop")]
    [Arguments("before", "writer")]
    [Arguments("before", "cancel")]
    [Arguments("prepared", "stop")]
    [Arguments("prepared", "writer")]
    [Arguments("prepared", "cancel")]
    [Arguments("prepared", "replaceDependency")]
    [Arguments("committed", "stop")]
    [Arguments("committed", "writer")]
    [Arguments("committed", "cancel")]
    public async Task ModuleImportKeepsIndependentOwnersAcrossPublication(string phase, string interruption)
    {
        using var journal = new ChangeJournal();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        using var caller = new CancellationTokenSource();
        using var load = new ModuleLoadContext();
        var contracts = load.LoadFixture("AotContracts");
        var services = load.LoadFixture("AotServices");
        var manifest = new ModuleChangeManifest(InitializedManifest(services));
        await using var node = SharpLinkNode.CreateBuilder()
            .UseGeneratedManifests([manifest, InitializedManifest(contracts)]).Build();
        await node.StartAsync(ct);
        await using var provider = await node.ImportModuleAsync(contracts, ct);
        var dependency = provider.Assets!;
        RecordModuleUsage("before", dependency.Usage);
        var committed = phase == "committed";
        var succeeds = committed || interruption == "writer";
        RpcModule? seed = null, published = null, replacement = null;
        Task<RpcModule>? other = null;
        Task? stop = null;

        void Interrupt()
        {
            journal.Step("interrupt", new { phase, interruption });
            if (interruption == "cancel") caller.Cancel();
            else if (interruption == "writer")
            {
                other = node.ImportModuleAsync(services, ct).AsTask();
                journal.Step("writerB", new { other.IsCompletedSuccessfully });
                Check(other.IsCompletedSuccessfully, "Competing importer did not commit at the barrier.");
            }
            else
            {
                stop = node.StopAsync(TimeSpan.Zero, ct);
                if (phase != "before")
                    Check(!node.ProducersDrained.IsCompleted, "Stop lost a pending importer.");
            }
        }

        async Task<RpcModule> Import() => await node.ImportModuleAsync(services, caller.Token);
        Task<RpcModule> pending;
        var reads = 0;
        using var resume = new ManualResetEventSlim();
        if (phase == "before")
        {
            Interrupt();
            if (stop != null) await stop;
            reads = manifest.Reads;
            pending = Import();
        }
        else
        {
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            manifest.Preparing = () =>
            {
                Check(!NodeChangeGate(node).IsHeldByCurrentThread, "Manifest enumerated under the node gate.");
                journal.Step("manifestPaused", new { manifest.Reads });
                ready.SetResult();
                resume.Wait(ct);
            };
            pending = Task.Factory.StartNew(Import, CancellationToken.None, TaskCreationOptions.LongRunning,
                TaskScheduler.Default).Unwrap();
            try
            {
                await Task.WhenAny(ready.Task, pending).WaitAsync(ct);
                Check(ready.Task.IsCompletedSuccessfully && !pending.IsCompleted, "Missed the import preparation.");
                CheckModuleOwners(node, provider);
                CheckModuleGraph(dependency, 1, 1);
                RecordModuleUsage("prepared", dependency.Usage);
                if (committed)
                {
                    // Let another graph win while the private candidate is paused.
                    // The pending import will share it, then drop its own dependency.
                    seed = await node.ImportModuleAsync(services, ct);
                    RecordModuleUsage("seed", dependency.Usage);
                    CheckModuleGraph(dependency, 1, 2);
                    BeforeModuleReturn(node, dependency, resume.Set, () => ModuleImports(node).Count == 3, () =>
                    {
                        published = ModuleImports(node).Single(m => m != seed && m != provider);
                        CheckModuleOwners(node, provider, seed, published);
                        Check(published.Assets == seed.Assets && published.ReferenceCount == 2,
                            "Importer published a second graph.");
                        journal.Step("published", new { pending.IsCompleted });
                        Interrupt();
                        Check(!pending.IsCompleted, "Importer returned before private graph cleanup.");
                        CheckModuleGraph(dependency, 1, 2);
                    });
                }
                else if (interruption == "replaceDependency")
                {
                    journal.Step("interrupt", new { phase, interruption });
                    await provider.DisposeAsync();
                    replacement = await node.ImportModuleAsync(contracts, ct);
                    journal.Step("writerB", new { replacement.ReferenceCount, replaced = replacement.Assets != dependency });
                    CheckModuleOwners(node, replacement);
                    Check(replacement.Assets != dependency, "A withdrawn dependency was reused.");
                    CheckModuleGraph(dependency, 0, 1);
                }
                else Interrupt();
                if (!committed) Check(!pending.IsCompleted, "Importer escaped its preparation barrier.");
            }
            finally
            {
                if (!committed) journal.Step("resumeManifest");
                resume.Set();
            }
        }

        if (succeeds)
        {
            var handle = await pending.WaitAsync(ct);
            var graph = handle.Assets!;
            RecordModuleUsage("writerA", graph.Usage);
            var owners = new List<RpcModule> { provider, handle };
            if (seed != null) owners.Add(seed);
            if (other != null) owners.Add(await other.WaitAsync(ct));
            if (other != null) RecordModuleUsage("sharedB", owners[^1].Usage);
            CheckModuleOwners(node, [.. owners]);
            Check((!committed || published == handle) && graph.Owner == services &&
                graph.Items[contracts] == dependency && owners.Skip(1).All(m => m.Assets == graph &&
                    m.ReferenceCount == owners.Count - 1), "Wrong import result or dependency owner.");
            CheckModuleGraph(graph, owners.Count - 1);
            CheckModuleGraph(dependency, 1, 1);
            foreach (var module in owners.Skip(1))
            {
                var remaining = graph.References - 1;
                await module.DisposeAsync();
                await module.DisposeAsync();
                Check(module.ReferenceCount == 0 && module.Usage == graph.Usage, "Dropped handle retained ownership.");
                CheckModuleGraph(graph, remaining);
                RecordModuleUsage("released", graph.Usage);
                CheckModuleGraph(dependency, 1, remaining == 0 ? 0 : 1);
            }
            CheckModuleOwners(node, provider);
        }
        else
        {
            if (interruption == "cancel")
                await ExpectAsync<OperationCanceledException>(() => pending.WaitAsync(ct),
                    e => e.CancellationToken == caller.Token && caller.IsCancellationRequested);
            else
                await ExpectAsync<RpcChangeException>(() => pending.WaitAsync(ct),
                    e => e.Code == (replacement == null ? RpcChangeCode.InvalidState : RpcChangeCode.Conflict));
            CheckModuleOwners(node, replacement ?? provider);
            CheckModuleGraph(dependency, replacement == null ? 1 : 0);
            if (replacement != null) CheckModuleGraph(replacement.Assets!, 1);
        }
        RecordModuleUsage("dependency", dependency.Usage);
        if (phase == "before") Check(manifest.Reads == reads, "Rejected or shared import read the manifest.");
        if (stop != null) await stop;
        journal.Step("settled", new { caller.IsCancellationRequested, manifest.Reads, node.State });
        var current = (replacement ?? provider).Assets!;
        await node.DisposeAsync().AsTask().WaitAsync(ct);
        CheckModuleOwners(node);
        CheckModuleGraph(current, 0);
        CheckModuleGraph(dependency, 0);
        RecordModuleUsage("releasedDependency", dependency.Usage);
        RecordModuleUsage("after", current.Usage);
    }
}
