namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    [Arguments("remove")]
    [Arguments("replace")]
    [Arguments("cancel")]
    public async Task TargetCommitRechecksOwnerRevisionAndCancellationAfterClockReturns(string operation)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var caller = new CancellationTokenSource();
        var ct = guard.Token;
        var clock = new AdmissionReentryClock();
        await using var node = SharpLinkNode.CreateBuilder().ConfigureRuntime(b => b.UseTimeProvider(clock)).Build();
        await node.StartAsync(ct);
        await using var target = await node.CreateTargetAsync("target", new([]), ct);
        var original = target.Current;
        Task<ChangeReceipt>? winner = null;
        // An empty candidate has no timer or dialer. Its first UTC read is
        // the expiry check at publication, after capturing the old revision.
        clock.OnUtcNow = () =>
        {
            if (operation == "cancel") caller.Cancel();
            else if (operation == "remove") winner = target.RemoveAsync(cancellationToken: ct).AsTask();
            else winner = target.ReplaceAsync(new([]), Timeout.InfiniteTimeSpan, cancellationToken: ct).AsTask();
        };
        var stale = target.ReplaceAsync(new([]), Timeout.InfiniteTimeSpan, cancellationToken: caller.Token).AsTask();
        if (operation == "cancel")
        {
            await ExpectAsync<OperationCanceledException>(() => stale.WaitAsync(ct), e => e.CancellationToken == caller.Token);
            Check(target.Revision == 1 && target.Current == original, "A cancelled candidate was published.");
            return;
        }

        await ExpectAsync<RpcChangeException>(() => stale.WaitAsync(ct), e => e.Code == RpcChangeCode.Conflict);
        var published = await winner!.WaitAsync(ct);
        await published.Retirement.WaitAsync(ct);
        Check(target.Revision == 2 && node.GetChange(published.OperationId) == published &&
            node.TryGetTarget(target.Name, out _) == (operation == "replace") &&
            (target.Current == original) == (operation == "remove"), "A stale candidate displaced the committed revision.");
    }

    [Test]
    public async Task TargetStatusReadsTheRevisionAfterClockReentry()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var clock = new AdmissionReentryClock();
        await using var node = SharpLinkNode.CreateBuilder().ConfigureRuntime(b => b.UseTimeProvider(clock)).Build();
        await node.StartAsync(ct);
        await using var target = await node.CreateTargetAsync("target", new([]), ct);
        Task<ChangeReceipt>? removal = null;
        clock.OnUtcNow = () => removal = target.RemoveAsync(cancellationToken: ct).AsTask();
        var status = target.Status;
        var receipt = await removal!.WaitAsync(ct);
        Check(status.Revision == receipt.Revision && !status.IsReady, "Target status retained the withdrawn revision.");
    }
}
