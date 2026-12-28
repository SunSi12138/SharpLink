using System;
using System.Threading;
using System.Threading.Tasks;
using SharpLink.Abstractions;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.UnitTests.Client;

public partial class SharpLinkClientInterceptorDeadlineTests
{
    private sealed class CountingDeadlineClaimSink : IDeadlineClaimSink
    {
        internal int Claims;
        public void TryClaimDeadline() => Interlocked.Increment(ref Claims);
    }

    [Test]
    public async Task DirectCombinedDeadlineAndCancellationShouldRetireOnlyDrainedReceipts()
    {
        var clock = new ManualTimeProvider();
        using var scheduler = new UnaryInterceptorDeadlineScheduler(clock);
        var pool = new UnaryInterceptorDeadlineRace.RetainedPool(clock, scheduler);
        var sink = new CountingDeadlineClaimSink();

        // 1. Happy path with both deadline and cancellable token reuses the pooled receipt.
        using var liveCts = new CancellationTokenSource();
        var deadline = RpcDeadline.Create(TimeSpan.FromSeconds(10), clock);
        var source1 = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var receipt1 = pool.RentTyped(new ValueTask<int>(source1.Task), deadline);
        var wait1 = receipt1.StartDirectAsync(sink, liveCts.Token);
        source1.SetResult(101);
        var value1 = await wait1.ConfigureAwait(false);
        Ensure(value1 == 101 && sink.Claims == 0, "combined deadline+cancellation direct path returns result");

        var source2 = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var receipt2 = pool.RentTyped(new ValueTask<int>(source2.Task), deadline);
        Ensure(ReferenceEquals(receipt1, receipt2), "successful combined deadline+cancellation receipt is reused");
        var wait2 = receipt2.StartDirectAsync(sink, liveCts.Token);
        source2.SetResult(202);
        Ensure(await wait2.ConfigureAwait(false) == 202, "reused combined receipt returns its own result");

        // 2. Cancellation wins before deadline, throws TaskCanceledException with exact token, discards receipt.
        using var cancelCts = new CancellationTokenSource();
        var source3 = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var receipt3 = pool.RentTyped(new ValueTask<int>(source3.Task), deadline);
        var wait3 = receipt3.StartDirectAsync(sink, cancelCts.Token);
        cancelCts.Cancel();
        Ensure(wait3.IsCanceled, "caller cancellation must be visible before consumption");
        try
        {
            await wait3.ConfigureAwait(false);
            throw new InvalidOperationException("expected caller cancellation");
        }
        catch (TaskCanceledException canceled) when (canceled.CancellationToken == cancelCts.Token)
        {
        }
        Ensure(sink.Claims == 0, "caller cancellation before deadline must not claim deadline");
        source3.SetResult(303);

        var source4 = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var receipt4 = pool.RentTyped(new ValueTask<int>(source4.Task), deadline);
        Ensure(!ReferenceEquals(receipt3, receipt4), "canceled combined receipt must not return to pool");

        // 3. Deadline wins before cancellation, claims sink, throws DeadlineExceeded, discards receipt.
        var wait4 = receipt4.StartDirectAsync(sink, liveCts.Token);
        clock.Advance(TimeSpan.FromSeconds(11));
        Ensure(wait4.IsFaulted, "deadline expiry must be visible before consumption");
        try
        {
            await wait4.ConfigureAwait(false);
            throw new InvalidOperationException("expected deadline exceeded");
        }
        catch (SharpLinkException expired) when (expired.Code == SharpLinkErrorCode.DeadlineExceeded)
        {
        }
        Ensure(sink.Claims == 1, "deadline expiry must claim deadline sink");
        source4.SetResult(404);

        var source5 = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var receipt5 = pool.RentTyped(new ValueTask<int>(source5.Task), RpcDeadline.Create(TimeSpan.FromSeconds(5), clock));
        Ensure(!ReferenceEquals(receipt4, receipt5), "timed-out combined receipt must not return to pool");
        source5.SetResult(505);
        Ensure(await receipt5.StartDirectAsync(sink, cancelCts.Token).ConfigureAwait(false) == 505,
            "completed source wins over pre-canceled token when deadline is still live");

        // 4. Pre-expired deadline wins over pre-canceled token.
        var expiredDeadline = RpcDeadline.Create(TimeSpan.FromSeconds(1), clock);
        clock.Advance(TimeSpan.FromSeconds(2));
        var source6 = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var receipt6 = pool.RentTyped(new ValueTask<int>(source6.Task), expiredDeadline);
        try
        {
            await receipt6.StartDirectAsync(sink, cancelCts.Token).ConfigureAwait(false);
            throw new InvalidOperationException("expected expired deadline precedence over cancellation");
        }
        catch (SharpLinkException expired) when (expired.Code == SharpLinkErrorCode.DeadlineExceeded)
        {
        }
        Ensure(sink.Claims == 2, "pre-expired deadline claims sink even with canceled token");
        source6.SetResult(606);
    }

    [Test]
    public async Task DirectWaitShouldConsumeLateFaultOnceAfterBothCancellationAndExpiry()
    {
        var clock = new ManualTimeProvider();
        var pool = new UnaryInterceptorDeadlineRace.RetainedPool(clock);
        foreach (var expire in new[] { false, true })
        {
            using var caller = new CancellationTokenSource();
            var sink = new CountingDeadlineClaimSink();
            var source = new PendingShortCircuitInterceptor(sourceBacked: true);
            var deadline = RpcDeadline.Create(TimeSpan.FromSeconds(1), clock);
            var receipt = pool.RentTyped<int>(source.CreateInvocation(), deadline);
            var pending = receipt.StartDirectAsync(sink, caller.Token).AsTask();
            if (expire)
                clock.Advance(TimeSpan.FromSeconds(1));
            else
                caller.Cancel();
            try
            {
                await pending.WaitAsync(TimeSpan.FromSeconds(5));
                throw new InvalidOperationException("expected cancellation or deadline");
            }
            catch (OperationCanceledException failure) when (!expire && failure.CancellationToken == caller.Token) { }
            catch (SharpLinkException failure) when (expire && failure.Code == SharpLinkErrorCode.DeadlineExceeded) { }
            Ensure(sink.Claims == (expire ? 1 : 0) && clock.ActiveTimerCount == 0, "terminal claim releases the timer");
            source.Publish(1, new InvalidOperationException("late fault"), default);
            await source.Consumed.WaitAsync(TimeSpan.FromSeconds(5));
            Ensure(source.Consumptions == 1, "late fault has a single physical observer");
        }
    }
}
