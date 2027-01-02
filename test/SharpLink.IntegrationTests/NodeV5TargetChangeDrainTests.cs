namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test, MatrixDataSource]
    public async Task TargetPublicationRetainsItsReceiptAndPendingResolver(
        [Matrix("replaceStamp", "replaceNumber", "replaceImplicit", "refreshStamp", "refreshImplicit",
            "removeStamp", "removeNumber", "removeImplicit")] string operation,
        [Matrix("published", "drain")] string phase, [Matrix("stop", "writer", "cancel")] string race,
        [Matrix(false, true)] bool useTry)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var resume = new ManualResetEventSlim(phase == "drain");
        var clock = new TargetReceiptClock(resume, ct);
        var node = SharpLinkNode.CreateBuilder().ConfigureRuntime(b => b.UseTimeProvider(clock)).Build();
        await using var nodeCleanup = new ChangeCleanup(node);
        await node.StartAsync(ct);
        var target = await node.CreateTargetAsync("owner", new([]), ct);
        await using var targetCleanup = new ChangeCleanup(target);
        var stamp = target.RevisionStamp;
        var published = stamp with { Revision = 2 };
        var original = target.Current;
        var publication = new TargetPublication(target, stamp, operation, useTry, caller.Token);
        using var copy = new TargetCopyBarrier(node, false, ct);
        var write = publication.Write(new(copy), TimeSpan.FromMinutes(1));
        var tail = new TargetTail(target, ct);
        await tail.BeginAsync();

        async Task InterruptAsync()
        {
            Check(target.RevisionStamp == published && (target.Current == original) == publication.Removes &&
                node.TryGetTarget("owner", out var active) == !publication.Removes &&
                (active == null || active == target), "The interruption did not follow the first publication.");
            if (race == "cancel") await caller.CancelAsync();
            else if (race == "stop") await node.StopAsync(TimeSpan.Zero, ct);
            else
            {
                var stale = await target.TryRemoveAsync(stamp, ct);
                Check(stale.Code == RpcChangeCode.Conflict && !stale.Succeeded && stale.Value == null,
                    "An outdated writer changed the published result.");
            }
        }

        ChangeReceipt receipt;
        try
        {
            if (phase == "drain")
            {
                receipt = await write.PublishAsync();
                CheckTargetReceipt(node, receipt, published);
                Check(!receipt.Retirement.WhenReleased.IsCompleted, "The old resolver was already released.");
                await InterruptAsync();
            }
            else if (publication.Removes) receipt = await write.PublishAsync(InterruptAsync);
            else
            {
                // Dispose the deadline only after the swap. No result can be
                // observed until the blocked timer disposal completes.
                var writer = Task.Run(() => write.PublishAsync(), ct);
                try
                {
                    if (await Task.WhenAny(writer, clock.Entered.Task).WaitAsync(ct) == writer) await writer;
                    Check(clock.Entered.Task.IsCompletedSuccessfully && !writer.IsCompleted,
                        "The deadline did not pause delivery.");
                    await InterruptAsync();
                    Check(!writer.IsCompleted, "The writer returned during deadline disposal.");
                }
                finally { resume.Set(); }
                receipt = await writer.WaitAsync(ct);
            }
            CheckTargetReceipt(node, receipt, published);
            Check(copy.Copies == (publication.Removes ? 0 : 1) &&
                publication.Resolutions == (publication.Refreshes ? 1 : 0), "Repeated preparation after publication.");
            await tail.CheckHeldAsync(receipt);
            if (publication.Removes)
                Check(ReferenceEquals(await target.RemoveAsync(published, ct), receipt),
                    "A repeated removal changed the original receipt.");
            else if (race == "stop")
            {
                var withdrawal = await target.RemoveAsync(target.RevisionStamp, ct);
                CheckTargetReceipt(node, withdrawal, stamp with { Revision = 3 });
                Check(receipt.OperationId != withdrawal.OperationId && !node.TryGetTarget("owner", out _),
                    "Stop lost its independent withdrawal.");
                await withdrawal.Retirement.WaitAsync(ct);
            }
        }
        finally
        {
            resume.Set();
            tail.Release();
        }

        await tail.CheckReleasedAsync(receipt);
        CheckTargetReceipt(node, receipt, published);
        var removed = publication.Removes || race == "stop";
        Check(target.SourceRevision == (publication.Refreshes ? 42 : -1) &&
            target.Revision == (race == "stop" && !publication.Removes ? 3 : 2) &&
            node.TryGetTarget("owner", out var current) == !removed && (removed || current == target),
            "The late resolver changed the target or resurrected a withdrawal.");
    }

    [Test, MatrixDataSource]
    public async Task TargetDisposalJoinsOneWithdrawalAcrossThePublicationGate(
        [Matrix("before", "prepared", "published", "drain")] string phase,
        [Matrix("stop", "writer")] string race)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var node = SharpLinkNode.CreateBuilder().Build();
        await using var nodeCleanup = new ChangeCleanup(node);
        await node.StartAsync(ct);
        var target = await node.CreateTargetAsync("owner", new([]), ct);
        var stamp = target.RevisionStamp;
        var tail = new TargetTail(target, ct);
        await tail.BeginAsync();
        var follows = phase is "published" or "drain";
        Task stop = Task.CompletedTask;
        ChangeReceipt? competing = null;
        void Interrupt()
        {
            Check(target.Revision == (follows ? 2 : 1), "Interruption ran at the wrong withdrawal phase.");
            if (race == "stop") stop = node.StopAsync(TimeSpan.Zero, ct);
            else if (!follows) competing = target.RemoveAsync(stamp, ct).GetAwaiter().GetResult();
            else
            {
                var stale = target.TryRemoveAsync(stamp, ct).GetAwaiter().GetResult();
                Check(stale.Code == RpcChangeCode.Conflict && !stale.Succeeded && stale.Value == null,
                    "A stale withdrawal replaced the disposal receipt.");
            }
        }

        ValueTask disposal;
        Task joined;
        ChangeReceipt receipt;
        try
        {
            if (phase == "before") Interrupt();
            disposal = phase == "prepared" ? AtNodeChangeGate(node, target.DisposeAsync, Interrupt) : target.DisposeAsync();
            if (phase == "published") Interrupt();
            receipt = await target.RemoveAsync(stamp with { Revision = 2 }, ct);
            CheckTargetReceipt(node, receipt, stamp with { Revision = 2 });
            if (phase == "drain")
            {
                Check(!receipt.Retirement.WhenReleased.IsCompleted, "Disposal abandoned the old resolver.");
                Interrupt();
            }
            await stop.WaitAsync(ct);
            joined = target.DisposeAsync().AsTask();
            Check((competing == null || ReferenceEquals(competing, receipt)) &&
                ReferenceEquals(target.Removed, receipt) && !node.TryGetTarget("owner", out _),
                "The two withdrawals did not agree on a receipt.");
            await tail.CheckHeldAsync(receipt);
            Check(!disposal.IsCompleted && !joined.IsCompleted, "A disposal finished before the resolver exited.");
        }
        finally { tail.Release(); }

        await Task.WhenAll(disposal.AsTask(), joined).WaitAsync(ct);
        await tail.CheckReleasedAsync(receipt);
        CheckTargetReceipt(node, receipt, stamp with { Revision = 2 });
        Check(target.Revision == 2 && target.SourceRevision == -1 && !node.TryGetTarget("owner", out _),
            "A late resolver or disposer created a second publication.");
    }
}
