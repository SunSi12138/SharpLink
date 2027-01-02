using System.Runtime.ExceptionServices;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_gate")]
    private static extern ref Lock NodeChangeGate(SharpLinkNode node);

    // For synchronous entry points whose first blocking operation is taking
    // the node gate. The dedicated thread must have entered the delegate
    // and parked before the gate owner runs the competing transition.
    // Neither delegate may wait for async cleanup. Await returned tasks outside.
    private static T AtNodeChangeGate<T>(SharpLinkNode node, Func<T> writer, Action interrupt)
    {
        var bound = TimeSpan.FromSeconds(10);
        var entered = false;
        T result = default!;
        ExceptionDispatchInfo? failure = null;
        var worker = new Thread(() =>
        {
            try
            {
                Volatile.Write(ref entered, true);
                result = writer();
            }
            catch (Exception error) { failure = ExceptionDispatchInfo.Capture(error); }
        })
        { IsBackground = true };

        bool parked;
        try
        {
            lock (NodeChangeGate(node))
            {
                worker.Start();
                parked = SpinWait.SpinUntil(() => !worker.IsAlive ||
                    Volatile.Read(ref entered) && (worker.ThreadState & System.Threading.ThreadState.WaitSleepJoin) != 0,
                    bound) && worker.IsAlive;
                if (parked)
                {
                    ChangeJournal.Current?.Step("writerParked");
                    interrupt();
                }
            }
        }
        finally
        {
            Check(worker.Join(bound), "Writer did not leave the node gate after release.");
            ChangeJournal.Current?.Step("writerJoined");
        }
        Check(parked, "Writer did not block at the expected node gate.");
        failure?.Throw();
        return result;
    }

    // Failure cleanup must not wait indefinitely on the same physical
    // retirement whose bounded assertion just failed. Always initiate real
    // disposal, including after the test's observation token has expired.
    private readonly struct ChangeCleanup(IAsyncDisposable owner) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
            => new(owner.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)));
    }

    // Independent observer tokens must not release the lease or interrupt
    // one another. Bound both observations even if cancellation regresses.
    private static async Task CancelChangeObserversAsync(Retirement retirement, CancellationToken ct)
    {
        using var wait = new CancellationTokenSource();
        using var drain = new CancellationTokenSource();
        ChangeJournal.Current?.Drain("observersStarting", retirement);
        var observer = retirement.WaitAsync(wait.Token);
        var grace = retirement.DrainAsync(TimeSpan.FromMinutes(1), drain.Token);
        Check(!observer.IsCompleted && !grace.IsCompleted, "The observer did not enter the pending retirement.");
        wait.Cancel();
        await ExpectAsync<OperationCanceledException>(() => observer.WaitAsync(ct), e => e.CancellationToken == wait.Token);
        ChangeJournal.Current?.Step("waitCancelled", new { observer.IsCanceled, GraceCompleted = grace.IsCompleted });
        Check(!grace.IsCompleted, "Canceling one observer interrupted another.");
        drain.Cancel();
        await ExpectAsync<OperationCanceledException>(() => grace.WaitAsync(ct), e => e.CancellationToken == drain.Token);
        ChangeJournal.Current?.Step("drainCancelled", new { grace.IsCanceled, retirement.ReferencesReleased });
    }

    // Keep the two API surfaces distinct, including the interval between
    // returning the synchronous ValueTask and the caller reading its result.
    private sealed class ChangeWrite<T>(bool useTry, Func<ValueTask<T>> direct,
        Func<ValueTask<ChangeResult<T>>> attempt) where T : class
    {
        internal async Task<T> PublishAsync(Func<Task>? beforeRead = null, bool synchronous = false)
        {
            if (useTry)
            {
                var pending = attempt();
                if (synchronous) Check(pending.IsCompletedSuccessfully, "The Try publication was not synchronous.");
                if (beforeRead != null) await beforeRead();
                var result = await pending;
                Check(result.Succeeded && result.Value != null && result.Code == null, "Try lost a committed result.");
                ChangeJournal.Current?.Published(result.Value!, useTry);
                return result.Value!;
            }
            var committed = direct();
            if (synchronous) Check(committed.IsCompletedSuccessfully, "The publication was not synchronous.");
            if (beforeRead != null) await beforeRead();
            var value = await committed;
            ChangeJournal.Current?.Published(value, useTry);
            return value;
        }

        internal async Task RejectAsync(RpcChangeCode? code, CancellationToken token)
        {
            if (code == null)
                await ExpectAsync<OperationCanceledException>(() => PublishAsync(), e => token.IsCancellationRequested && e.CancellationToken == token);
            else if (!useTry)
                await ExpectAsync<RpcChangeException>(() => direct().AsTask(), e => e.Code == code);
            else
            {
                var result = await attempt();
                ChangeJournal.Current?.Step("tryRejected", new { Code = result.Code?.ToString(), result.Succeeded });
                Check(!result.Succeeded && result.Value == null && result.Code == code,
                    $"Expected {code}, got {result.Code}.");
            }
        }
    }
}
