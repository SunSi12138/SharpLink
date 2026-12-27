using System.Threading;
using System.Threading.RateLimiting;
using SharpLink.Server;

namespace SharpLink.UnitTests.Server;

public sealed partial class AdmissionControlTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RetainedWaiterFlowsOnlyTheRegisteringContext(bool publishFirst)
    {
        using var limiter = new ResizableConcurrencyState(1);
        var ambient = new AsyncLocal<int>();
        for (var generation = 1; generation <= 3; generation++)
        {
            using var holder = limiter.AttemptAcquire(1);
            var pending = limiter.AcquireAsyncForAdmission(captureTargetVersion: false, CancellationToken.None);
            Ensure(!pending.IsCompleted && limiter.RetainedAdmissionWaitersForTests == 0,
                "each generation must rent a waiter and queue behind the holder");
            var awaiter = pending.ConfigureAwait(false).GetAwaiter();
            var observed = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Resume()
            {
                var value = ambient.Value;
                ambient.Value = -1;
                observed.TrySetResult(value);
            }

            ambient.Value = 77;
            if (publishFirst)
                holder.Dispose();
            ambient.Value = generation;
            if (generation == 2)
                awaiter.UnsafeOnCompleted(Resume);
            else
                awaiter.OnCompleted(Resume);
            ambient.Value = 77;
            if (!publishFirst)
                holder.Dispose();

            var actual = await observed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            using var grant = awaiter.GetResult();
            Ensure(actual == (generation == 2 ? 0 : generation) && ambient.Value == 77,
                "only safe registration may flow the consumer context across a grant");
            Ensure(grant.IsAcquired && limiter.RetainedAdmissionWaitersForTests == 1,
                "the consumed grant must be ready for reuse by the next generation");
        }
        Ensure(limiter.ActiveCount == 0 && limiter.WaitingCount == 0,
            "all physical permits must be returned");
    }

    private static async Task VerifyAdmissionWaiterRetentionBoundariesAsync()
    {
        using var limiter = new ResizableConcurrencyState(1);
        using var first = limiter.AttemptAcquire(1);
        using var earlyCaller = new CancellationTokenSource();
        limiter.BeforeWaiterRegistrationForTests = first.Dispose;
        var early = limiter.AcquireAsyncForAdmission(captureTargetVersion: false, earlyCaller.Token);
        limiter.BeforeWaiterRegistrationForTests = null;
        Ensure(early.IsCompletedSuccessfully, "the first grant must beat cancellation registration");
        using var earlyLease = await early;
        Ensure(earlyLease.IsAcquired && limiter.RetainedAdmissionWaitersForTests == 0,
            "a grant that beat registration must never enter the cache");

        using var registeredCaller = new CancellationTokenSource();
        var registered = limiter.AcquireAsyncForAdmission(captureTargetVersion: false, registeredCaller.Token);
        Ensure(!registered.IsCompleted && limiter.WaitingCount == 1,
            "the next registration must own a real queued waiter");
        earlyLease.Dispose();
        Ensure(registered.IsCompletedSuccessfully && limiter.RetainedAdmissionWaitersForTests == 0,
            "publication alone cannot return an unconsumed source");
        using var registeredLease = await registered;
        Ensure(registeredLease.IsAcquired && limiter.RetainedAdmissionWaitersForTests == 1,
            "the consumed, fully retired grant must be reusable");

        using var nextCaller = new CancellationTokenSource();
        var next = limiter.AcquireAsyncForAdmission(captureTargetVersion: false, nextCaller.Token);
        Ensure(!next.IsCompleted && limiter.WaitingCount == 1 && limiter.RetainedAdmissionWaitersForTests == 0,
            "the next acquisition must rent that same retained source");
        earlyCaller.Cancel();
        registeredCaller.Cancel();
        Ensure(!next.IsCompleted && limiter.WaitingCount == 1,
            "canceling either old caller cannot reach the newly rented source");

        registeredLease.Dispose();
        Ensure(next.IsCompletedSuccessfully && limiter.ActiveCount == 1, "the new grant must own one physical permit");
        limiter.Dispose();
        using (var late = await next)
            Ensure(late.IsAcquired && limiter.RetainedAdmissionWaitersForTests == 0,
                "retiring a limiter cannot reclaim or recache an unconsumed grant");
        Ensure(limiter.ActiveCount == 0 && limiter.WaitingCount == 0,
            "the accepted permit must still be releasable after retirement");

        using var bounded = new ResizableConcurrencyState(1);
        using var holder = bounded.AttemptAcquire(1);
        var batch = new ValueTask<RateLimitLease>[24];
        for (int i = 0; i < batch.Length; i++)
            batch[i] = bounded.AcquireAsyncForAdmission(captureTargetVersion: false, CancellationToken.None);
        Ensure(bounded.WaitingCount == batch.Length,
            "the retention bound must be exercised by a real burst of queued receipts");
        bounded.Resize(batch.Length + 1);
        Ensure(bounded.RetainedAdmissionWaitersForTests == 0,
            "granted but unobserved receipts must remain outside the cache");
        foreach (var pending in batch)
        {
            using var lease = await pending;
            Ensure(lease.IsAcquired, "the resized limiter must publish all original grants");
        }
        Ensure(bounded.RetainedAdmissionWaitersForTests == 16 && bounded.ActiveCount == 1,
            "the queue may retain only the bounded count, independently of physical grants");
        bounded.Dispose();
        Ensure(bounded.RetainedAdmissionWaitersForTests == 0,
            "disposing a retired limiter releases all of its retained receipts");

        using var taskLimiter = new ResizableConcurrencyState(1);
        using var taskHolder = taskLimiter.AttemptAcquire(1);
        var legacy = taskLimiter.AcquireAsync(1).AsTask();
        Ensure(!legacy.IsCompleted && taskLimiter.WaitingCount == 1, "the RateLimiter entry must really queue");
        taskHolder.Dispose();
        using var legacyLease = await legacy;
        Ensure(legacyLease.IsAcquired && ReferenceEquals(legacyLease, await legacy) &&
               taskLimiter.RetainedAdmissionWaitersForTests == 0,
            "the RateLimiter entry must remain Task-backed and separate from the admission cache");
    }
}
