using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    [Arguments("caller", false)]
    [Arguments("shutdown", false)]
    [Arguments("timeout", false)]
    [Arguments("clock", false)]
    [Arguments("caller", true)]
    [Arguments("shutdown", true)]
    public async Task InterceptorParentSamplingPreservesTheFirstCauseBeforeUserEntry(string cause, bool worker)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var caller = new CancellationTokenSource();
        using var shutdown = new CancellationTokenSource();
        var local = new ManualTimeProvider();
        var source = new ParentSamplingClock();
        var limit = TimeSpan.FromSeconds(5);
        var parent = new ForeignParentDeadline(new(RpcDeadline.Create(limit, source), source));
        var deadline = RpcDeadline.Create(limit, local) with { Source = parent };
        var budget = new InterceptorBudget(deadline, local, caller.Token, shutdown.Token);
        var pipeline = new NodePipeline([], true).Enter(false);
        var entered = false;
        // A provider can throw the same code as Refresh. Preserve its exception by identity.
        var fault = new SharpLinkException(SharpLinkErrorCode.DeadlineExceeded, "Clock failed.");
        try
        {
            // Install only after timer setup. RunAsync samples once inline and again on the worker.
            if (worker) source.AfterSample = () => source.AfterSample = Interrupt;
            else source.AfterSample = Interrupt;

            Task Run() => budget.RunAsync<int>(() =>
            {
                entered = true;
                return new(42);
            }).AsTask().WaitAsync(guard.Token);

            if (cause == "caller")
                await ExpectAsync<OperationCanceledException>(Run, e => e.CancellationToken == caller.Token);
            else if (cause == "shutdown")
                await ExpectAsync<SharpLinkException>(Run, e => e.Code == SharpLinkErrorCode.Unavailable);
            else if (cause == "clock")
                await ExpectAsync<SharpLinkException>(Run, e => ReferenceEquals(e, fault));
            else
                await ExpectAsync<SharpLinkException>(Run, e => e.Code == SharpLinkErrorCode.DeadlineExceeded);
        }
        finally
        {
            // WaitAsync can end before the worker reaches user code. Join the physical lease first.
            budget.Release(pipeline, false, null);
            await pipeline.Retire().WaitAsync(guard.Token);
        }
        Check(!entered, "An interceptor entered user code after cancellation during parent sampling.");
        Check(local.ActiveTimerCount == 0, "The interrupted interceptor retained its deadline timer.");

        void Interrupt()
        {
            if (cause == "shutdown") shutdown.Cancel();
            else if (cause != "timeout") caller.Cancel();
            if (cause == "clock") throw fault;
            // Inline, let the local timer fire after the first cause. On the worker the
            // parent refresh returns normally and cancellation alone must prevent entry.
            if (!worker) local.Advance(limit);
        }
    }
}
