namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test, NotInParallel]
    [Arguments("import", "stop")]
    [Arguments("import", "writer")]
    [Arguments("import", "cancel")]
    [Arguments("dispose", "stop")]
    [Arguments("dispose", "writer")]
    public async Task ModuleChangesPreserveTheWithdrawnProxyCall(string operation, string interruption)
    {
        using var journal = new ChangeJournal();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        using var caller = new CancellationTokenSource();
        using var load = new ModuleLoadContext();
        var contracts = load.LoadFixture("AotContracts");
        var contract = contracts.GetType("SharpLink.AotContracts.ISecondAotService", true)!;
        var multiply = contract.GetMethod("MultiplyAsync")!;
        Task<int> Call(object proxy, int value) => ((ValueTask<int>)multiply.Invoke(proxy, [value])!).AsTask();

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var node = SharpLinkNode.CreateBuilder().UseGeneratedManifests([]).Build();
        // The generated proxy pins its exact dynamic graph before invoking the
        // outbound interceptor. Keep that invocation alive even through stop.
        var policy = await node.ReplaceInterceptorsAsync([SharpLinkInterceptorRegistration.Around<int, int>(
            (value, _, _) =>
            {
                if (value != 21) return new(value * 2);
                entered.SetResult();
                return new(resume.Task);
            })], outbound: true, cancellationToken: ct);
        await node.StartAsync(ct);
        await using var original = await node.ImportModuleAsync(contracts, ct);
        var old = original.Assets!;
        journal.Receipt("interceptor", policy);
        var peer = node.Peers.GetEndpoint("test");
        var proxy = ModuleProxy(peer, contract);
        var call = Call(proxy, 21);
        RpcModule? imported = null, other = null;
        ModuleAssets? current = null;
        Task? disposing = null;
        try
        {
            if (await Task.WhenAny(entered.Task, call).WaitAsync(ct) == call) await call;
            Check(entered.Task.IsCompletedSuccessfully && !call.IsCompleted, "The old proxy never held its call.");
            CheckModuleGraph(old, 1, operations: 1);
            RecordModuleUsage("before", old.Usage);
            await original.DisposeAsync();
            CheckProxyWithdrawn(node, contract);
            RecordModuleUsage("withdrawn", old.Usage);
            CheckModuleGraph(old, 0, operations: 1);
            if (operation == "import")
            {
                imported = await node.ImportModuleAsync(contracts, caller.Token);
                RecordModuleUsage("writerA", imported.Usage);
                Check(imported.Assets != old && imported.ReferenceCount == 1, "Reimport revived the old graph.");
            }
            else journal.Step("writerA", new { original.ReferenceCount });

            journal.Step("interrupt", new { interruption, call.IsCompleted });
            if (interruption == "writer") other = await node.ImportModuleAsync(contracts, ct);
            else if (interruption == "cancel") caller.Cancel();
            else
            {
                await node.StopAsync(TimeSpan.Zero, ct);
                await ExpectAsync<SharpLinkException>(() => call.WaitAsync(ct),
                    e => e.Code == SharpLinkErrorCode.Unavailable);
                disposing = node.DisposeAsync().AsTask();
                Check(!disposing.IsCompleted, "Node disposal escaped the detached interceptor.");
            }

            await original.DisposeAsync();
            if (other != null) RecordModuleUsage("writerB", other.Usage);
            journal.Step("attempt", new
            {
                caller.IsCancellationRequested,
                disposalCompleted = disposing?.IsCompleted,
                call.IsCompleted,
                node.State
            });
            var live = new[] { imported, other }.OfType<RpcModule>().ToArray();
            Check(ModuleImports(node).Count == live.Length && ModuleImports(node).SetEquals(live) &&
                ModuleDirectory(node).Count == 0 && ReferenceEquals(ModuleHistory(node).Single(), policy) &&
                node.InterceptorRevisionStamp == policy.RevisionStamp, "Module change altered unrelated publications.");
            if (live.Length != 0)
            {
                current = live[0].Assets!;
                journal.Step("ownership", new
                {
                    replaced = current != old,
                    shared = live.All(m => m.Assets == current),
                    holders = live.Length
                });
                Check(current != old && live.All(m => m.Assets == current && m.ReferenceCount == live.Length),
                    "Imports redirected or lost the current owner.");
                CheckModuleGraph(current, live.Length);
                RecordModuleUsage("live", current.Usage);
            }
            if (disposing == null)
            {
                await ExpectAsync<SharpLinkException>(() => Call(proxy, 3), e => e.Code == SharpLinkErrorCode.RouteRetired);
                var value = await Call(ModuleProxy(peer, contract), 3).WaitAsync(ct);
                var oldCompleted = call.IsCompleted;
                journal.Step("newProxy", new { value, oldCompleted });
                Check(value == 6 && !oldCompleted,
                    "A new proxy lost its graph or released the old call.");
            }
            RecordModuleUsage("held", old.Usage);
            Check(original.ReferenceCount == 0 && original.Usage.UnloadBlocker == RpcChangeCode.InUse,
                "Withdrawal lost the physical holder.");
            CheckModuleGraph(old, 0, operations: 1);
        }
        finally
        {
            journal.Step("resumeProxy");
            resume.TrySetResult(42);
        }

        if (disposing == null)
        {
            var value = await call.WaitAsync(ct);
            journal.Step("oldProxy", value);
            Check(value == 42, "The original proxy lost its result.");
            CheckModuleGraph(old, 0);
            CheckModuleGraph(current!, imported != null && other != null ? 2 : 1);
        }
        await (disposing ?? node.DisposeAsync().AsTask()).WaitAsync(ct);
        CheckModuleGraph(old, 0);
        if (current != null) CheckModuleGraph(current, 0);
        if (current != null) RecordModuleUsage("released", current.Usage);
        journal.Step("cleanup", new { node.State, call.IsCompleted, disposalCompleted = disposing?.IsCompleted });
        RecordModuleUsage("after", old.Usage);
        Check(ModuleImports(node).Count == 0 && original.Usage == default &&
            imported?.Assets == null && other?.Assets == null, "Node shutdown leaked a module.");
    }
}
