namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RefreshObservesCallerCancellationDuringExpirySetupBeforeStartingDials(bool useTry)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        using var caller = new CancellationTokenSource();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var clock = new AdmissionReentryClock();
        var dial = new FrozenTargetDialer();
        await using var node = SharpLinkNode.CreateBuilder().ConfigureRuntime(b => b.UseTimeProvider(clock))
            .Dial("wait", () => dial).AllowAnonymous("wait").Build();
        await node.StartAsync(ct);
        await using var target = await node.CreateTargetAsync("owner", new([]), ct);
        var stamp = target.RevisionStamp;
        var original = target.Current;
        Task cancellation = Task.CompletedTask;
        CancellationTokenRegistration registration = default;

        ValueTask<NodeTargetResolution> Resolve(CancellationToken _)
        {
            // A nonempty snapshot must wait for readiness. Its expiry monitor
            // samples UTC synchronously before scheduling the first dial.
            clock.OnUtcNow = () =>
            {
                Check(!NodeChangeGate(node).IsHeldByCurrentThread, "Expiry setup held the node lock.");
                registration = caller.Token.Register(() =>
                {
                    entered.Set();
                    release.Wait(TimeSpan.FromSeconds(30));
                });
                cancellation = caller.CancelAsync();
                entered.Wait(ct);
            };
            return new(new NodeTargetResolution(42, new(["wait"]), clock.Now.AddDays(1)));
        }

        try
        {
            var timeout = Timeout.InfiniteTimeSpan;
            Task pending = useTry ? target.TryRefreshAsync(Resolve, timeout, stamp, caller.Token).AsTask()
                : target.RefreshAsync(Resolve, timeout, stamp, caller.Token).AsTask();
            // A stray dial must fail immediately. Suppressing dials alone
            // must not leave the observer waiting for an impossible Ready.
            try { await Task.WhenAny(pending, dial.Started.Task).WaitAsync(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw new InvalidOperationException("Refresh waited for readiness behind the blocked caller callback.");
            }
            Check(!dial.Started.Task.IsCompleted, "The withdrawn snapshot started a dial during warm-up.");
            await ExpectAsync<OperationCanceledException>(() => pending, e => e.CancellationToken == caller.Token);
            Check(entered.IsSet && !cancellation.IsCompleted && !ct.IsCancellationRequested,
                "Refresh did not finish while the caller callback was blocked.");
            Check(target.RevisionStamp == stamp && target.Current == original && target.SourceRevision == -1,
                "The withdrawn snapshot changed the published target.");
        }
        finally
        {
            dial.Return.TrySetResult();
            release.Set();
            await cancellation.WaitAsync(TimeSpan.FromSeconds(5));
            await registration.DisposeAsync();
        }

        var replacement = await target.ReplaceAsync(new([]), Timeout.InfiniteTimeSpan, stamp, ct);
        CheckTargetReceipt(node, replacement, stamp with { Revision = 2 });
        await replacement.Retirement.WaitAsync(ct);
        Check(dial.Count == 0, "A late dial escaped cancellation during expiry setup.");
    }
}
