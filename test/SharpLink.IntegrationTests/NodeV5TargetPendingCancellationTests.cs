namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test, MatrixDataSource]
    public async Task TargetWritersObserveCancellationBeforeCallbacksReachTheChange(
        [Matrix("replaceStamp", "refreshStamp")] string operation, [Matrix(false, true)] bool useTry,
        [Matrix(false, true)] bool atCommit)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        using var caller = new CancellationTokenSource();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var clock = new AdmissionReentryClock();
        await using var node = SharpLinkNode.CreateBuilder().ConfigureRuntime(b => b.UseTimeProvider(clock)).Build();
        await node.StartAsync(ct);
        await using var target = await node.CreateTargetAsync("owner", new([]), ct);
        var stamp = target.RevisionStamp;
        var original = target.Current;
        using var copy = new TargetCopyBarrier(node, !atCommit, ct);
        var publication = new TargetPublication(target, stamp, operation, useTry, caller.Token);
        var write = publication.Write(new(copy), Timeout.InfiniteTimeSpan);
        Task cancellation = Task.CompletedTask;
        CancellationTokenRegistration registration = default;
        void Interrupt()
        {
            Check(!NodeChangeGate(node).IsHeldByCurrentThread, "Target preparation held the node lock.");
            registration = caller.Token.Register(() =>
            {
                entered.Set();
                release.Wait(ct);
            });
            cancellation = caller.CancelAsync();
            entered.Wait(ct);
        }

        Task Reject() => write.RejectAsync(null, caller.Token);
        try
        {
            if (atCommit)
            {
                clock.OnUtcNow = Interrupt;
                await Reject().WaitAsync(ct);
            }
            else await copy.InterruptAsync(Reject, Interrupt);
            Check(entered.IsSet && !cancellation.IsCompleted && copy.Copies == 1 &&
                publication.Resolutions == (publication.Refreshes ? 1 : 0),
                "The cancellation did not race with the intended stage of the write.");
            Check(target.RevisionStamp == stamp && target.Current == original && target.SourceRevision == -1,
                "A withdrawn change modified the published target.");
        }
        finally
        {
            release.Set();
            await cancellation.WaitAsync(ct);
            await registration.DisposeAsync();
        }

        var replacement = await target.ReplaceAsync(new([]), Timeout.InfiniteTimeSpan, stamp, ct);
        CheckTargetReceipt(node, replacement, stamp with { Revision = 2 });
        await replacement.Retirement.WaitAsync(ct);
    }
}
