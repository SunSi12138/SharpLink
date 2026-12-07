namespace SharpLink.Abstractions;

internal static partial class SharpLinkTimer
{
    internal static readonly TimeSpan MaximumDelay = TimeSpan.FromMilliseconds(int.MaxValue);
    private static readonly Task Never = Task.Delay(Timeout.InfiniteTimeSpan);



    internal static async ValueTask DelayAsync(
        TimeSpan delay,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        while (delay > MaximumDelay)
        {
            await Task.Delay(MaximumDelay, timeProvider, cancellationToken).ConfigureAwait(false);
            delay -= MaximumDelay;
        }
        await Task.Delay(delay, timeProvider, cancellationToken).ConfigureAwait(false);
    }

    internal static async ValueTask<bool> DelayAsync(
        TimeSpan delay,
        RpcDeadline deadline,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentOutOfRangeException.ThrowIfLessThan(delay, TimeSpan.Zero);
        if (!deadline.HasValue)
        {
            await DelayAsync(delay, timeProvider, cancellationToken).ConfigureAwait(false);
            return true;
        }
        if (deadline.IsExpired(timeProvider))
            return false;

        while (delay > TimeSpan.Zero)
        {
            var slice = delay > MaximumDelay ? MaximumDelay : delay;
            if (deadline.WouldExpireBeforeOrAt(slice, timeProvider))
            {
                // A delay that reaches the boundary cannot win a tie with the call deadline.
                // Wait only for the deadline/caller-cancellation contender rather than arming
                // a same-time delay whose callback ordering would otherwise decide the result.
                return await WaitAsync(
                    Never, deadline, timeProvider, cancellationToken).ConfigureAwait(false);
            }

            using var delayCancellation =
                CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var delayTask = Task.Delay(slice, timeProvider, delayCancellation.Token);
            try
            {
                if (!await WaitAsync(
                        delayTask, deadline, timeProvider, cancellationToken).ConfigureAwait(false))
                {
                    delayCancellation.Cancel();
                    try { await delayTask.ConfigureAwait(false); }
                    catch (OperationCanceledException) { }
                    return false;
                }
            }
            catch
            {
                delayCancellation.Cancel();
                try { await delayTask.ConfigureAwait(false); }
                catch (OperationCanceledException) { }
                throw;
            }
            delay -= slice;
        }
        return true;
    }

    // Retry has no physical source to await between attempts. For a single timed
    // slice on the system clock, backoff and the call deadline can share one
    // wake-up; shutdown cancels that wait without starting a second delay task.
    internal static async ValueTask<bool> WaitForRetryWakeAsync(
        TimeSpan delay,
        RpcDeadline deadline,
        TimeProvider timeProvider,
        CancellationToken shutdownToken)
    {
        var timestamp = timeProvider.GetTimestamp();
        if (deadline.IsExpired(timestamp))
            return false;

        // Compare and project from the same instant. Preemption between these
        // operations must not move the selected timer past the original deadline.
        var frequency = timeProvider.TimestampFrequency;
        var configuredWake = RpcDeadline.Create(delay, timestamp, frequency);
        var deadlineFirst = deadline.IsEarlierOrEqual(configuredWake, timestamp);
        // Keep the deadline tie on the configured delay, and only round the
        // wake selected for a retry as System Task.Delay would.
        var wake = deadline;
        if (!deadlineFirst)
        {
            var fractionalTicks = delay.Ticks % TimeSpan.TicksPerMillisecond;
            wake = fractionalTicks == 0 ? configuredWake :
                RpcDeadline.Create(TimeSpan.FromTicks(delay.Ticks - fractionalTicks), timestamp, frequency);
        }
        if (deadline.IsExpired(timeProvider))
            return false;
        shutdownToken.ThrowIfCancellationRequested();

        using var signal = new AbsoluteDeadlineSignal(wake, timeProvider, useSystemTimerQuantum: true);
        using var cancellation = signal.ObserveWaitCancellation(shutdownToken);
        try
        {
            await signal.Completion.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deadline.IsExpired(timeProvider))
        {
            return false;
        }

        return !deadlineFirst && !deadline.IsExpired(timeProvider);
    }

    internal static async ValueTask<bool> WaitAsync(
        Task task,
        RpcDeadline deadline,
        TimeProvider timeProvider,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(timeProvider);
        if (deadline.IsExpired(timeProvider))
            return false;
        if (task.IsCompleted)
            return await ClaimTaskCompletionAsync(task, deadline, timeProvider).ConfigureAwait(false);

        // Preserve a caller cancellation that was already terminal before timer ownership begins.
        // Keep this after the source-completed fast path so an already-completed source retains its
        // existing priority, but before CreateTimer can advance the provider to the deadline.
        cancellationToken.ThrowIfCancellationRequested();

        // Establish timer ownership before sampling the relative delay that will represent the
        // absolute deadline. A TimeProvider is allowed to advance while CreateTimer runs; creating
        // the timer disarmed first prevents that arm latency from being added to a stale remaining
        // duration. AbsoluteDeadlineSignal then re-samples the deadline and programs the owned timer.
        using var deadlineSignal = new AbsoluteDeadlineSignal(deadline, timeProvider);
        if (deadlineSignal.IsCompleted)
            return false;

        using var waitCancellation =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var waitTask = task.WaitAsync(waitCancellation.Token);
        var completed = await Task.WhenAny(waitTask, deadlineSignal.Completion).ConfigureAwait(false);
        if (ReferenceEquals(completed, deadlineSignal.Completion))
        {
            if (task.IsCompleted)
                return await ClaimTaskCompletionAsync(task, deadline, timeProvider).ConfigureAwait(false);

            waitCancellation.Cancel();
            try { await waitTask.ConfigureAwait(false); }
            catch (OperationCanceledException) { }

            if (task.IsCompleted)
                return await ClaimTaskCompletionAsync(task, deadline, timeProvider).ConfigureAwait(false);
            return false;
        }

        try
        {
            await waitTask.ConfigureAwait(false);
            return await ClaimTaskCompletionAsync(task, deadline, timeProvider).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (
            cancellationToken.IsCancellationRequested && !task.IsCompleted)
        {
            if (deadline.IsExpired(timeProvider))
                return false;

            // WaitAsync observes the linked waiter token. Re-publish caller cancellation with
            // the original token so the public cancellation identity contract remains intact.
            cancellationToken.ThrowIfCancellationRequested();
            throw;
        }
        catch
        {
            if (task.IsCompleted)
                return await ClaimTaskCompletionAsync(task, deadline, timeProvider).ConfigureAwait(false);
            throw;
        }
    }

    // The timed client Unary interceptor already has a unique Task receipt for
    // its physical invocation. There is no independent waiter cancellation:
    // cancellation of the invocation itself is still a source terminal outcome.
    // Race the two existing tasks directly rather than allocate a linked CTS
    // and a cancellable Task.WaitAsync proxy. WhenAny removes its registration
    // from the losing task; the caller still observes an abandoned invocation.
    internal static async ValueTask<bool> WaitForUnaryInterceptorDeadlineAsync(
        Task task,
        RpcDeadline deadline,
        TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(timeProvider);
        if (deadline.IsExpired(timeProvider))
            return false;
        if (task.IsCompleted)
            return await ClaimTaskCompletionAsync(task, deadline, timeProvider).ConfigureAwait(false);

        // Keep the existing absolute timer creation, arm/recheck and disposal.
        using var deadlineSignal = new AbsoluteDeadlineSignal(deadline, timeProvider);
        if (deadlineSignal.IsCompleted)
            return false;

        var completed = await Task.WhenAny(task, deadlineSignal.Completion).ConfigureAwait(false);
        if (ReferenceEquals(completed, deadlineSignal.Completion))
        {
            // A readiness notification is not a terminal claim. Source completion
            // still checks the frozen clock, so deadline wins an exact tie.
            return task.IsCompleted &&
                await ClaimTaskCompletionAsync(task, deadline, timeProvider).ConfigureAwait(false);
        }

        // Preserve the original source-terminal arbitration, including faults and
        // canceled source tasks. Do not synthesize cancellation of the waiter.
        try
        {
            await task.ConfigureAwait(false);
            return await ClaimTaskCompletionAsync(task, deadline, timeProvider).ConfigureAwait(false);
        }
        catch
        {
            return await ClaimTaskCompletionAsync(task, deadline, timeProvider).ConfigureAwait(false);
        }
    }

    private sealed class AbsoluteDeadlineSignal : IDisposable
    {
        private readonly RpcDeadline _deadline;
        private readonly TimeProvider _timeProvider;
        private readonly TaskCompletionSource _completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ITimer _timer;

        internal AbsoluteDeadlineSignal(
            RpcDeadline deadline, TimeProvider timeProvider, bool useSystemTimerQuantum = false)
        {
            _deadline = deadline;
            _timeProvider = timeProvider;

            // Create the timer without a due time so timer ownership is established before the
            // absolute deadline is projected into a relative delay.
            _timer = timeProvider.CreateTimer(
                useSystemTimerQuantum
                    ? static state => ((AbsoluteDeadlineSignal)state!).OnTimer(useSystemTimerQuantum: true)
                    : static state => ((AbsoluteDeadlineSignal)state!).OnTimer(useSystemTimerQuantum: false),
                this,
                Timeout.InfiniteTimeSpan,
                Timeout.InfiniteTimeSpan);
            ArmFromAbsoluteDeadline(useSystemTimerQuantum);
        }

        internal Task Completion => _completion.Task;

        internal bool IsCompleted => _completion.Task.IsCompleted;

        // Timer and cancellation compete for the same signal without canceling or
        // consuming any physical source owned by the operation awaiting the signal.
        internal CancellationTokenRegistration ObserveWaitCancellation(CancellationToken token)
            => token.UnsafeRegister(static (state, canceledToken) =>
                ((AbsoluteDeadlineSignal)state!)._completion.TrySetCanceled(canceledToken), this);

        private void OnTimer(bool useSystemTimerQuantum)
        {
            if (_deadline.IsExpired(_timeProvider))
            {
                _completion.TrySetResult();
                return;
            }

            ArmFromAbsoluteDeadline(useSystemTimerQuantum);
        }

        private void ArmFromAbsoluteDeadline(bool useSystemTimerQuantum)
        {
            var remaining = _deadline.GetRemaining(_timeProvider);
            if (remaining == TimeSpan.Zero)
            {
                _completion.TrySetResult();
                return;
            }

            var dueTime = remaining > MaximumDelay ? MaximumDelay : remaining;
            // The system timer truncates fractional milliseconds. Avoid repeatedly
            // scheduling a zero-delay callback while a positive retry wake is due.
            if (useSystemTimerQuantum && dueTime.Ticks < TimeSpan.TicksPerMillisecond)
                dueTime = TimeSpan.FromMilliseconds(1);
            _timer.Change(dueTime, Timeout.InfiniteTimeSpan);

            // The clock can cross the absolute deadline after GetRemaining but before Change
            // installs the relative delay. Complete the signal now instead of waiting for that
            // stale delay; TrySetResult also tolerates a timer callback winning the same race.
            if (_deadline.IsExpired(_timeProvider))
                _completion.TrySetResult();
        }

        public void Dispose() => _timer.Dispose();
    }

    private static async ValueTask<bool> ClaimTaskCompletionAsync(
        Task task,
        RpcDeadline deadline,
        TimeProvider timeProvider)
    {
        // Task.WaitAsync forwards source success, faults, and cancellation directly. Re-arbitrate
        // every source terminal outcome at one boundary before observing/rethrowing it so a source
        // task that becomes terminal after the RPC deadline cannot replace DeadlineExceeded.
        if (deadline.IsExpired(timeProvider))
            return false;
        await task.ConfigureAwait(false);
        return true;
    }



    internal static async ValueTask<bool> WaitAsync(
        Task task,
        TimeSpan timeout,
        TimeProvider timeProvider,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentOutOfRangeException.ThrowIfLessThan(timeout, TimeSpan.Zero);

        // Generic graceful-drain/remove waits are not RPC lifetimes and therefore do not inherit
        // the modular half-ring restriction used by RpcDeadline. Preserve TimeSpan.MaxValue as an
        // effectively unbounded wait, but keep it provider-driven and bounded to the runtime's
        // timer range so fake/custom providers retain deterministic timer ownership.
        if (timeout == TimeSpan.MaxValue)
        {
            while (true)
            {
                if (task.IsCompleted)
                {
                    await task.ConfigureAwait(false);
                    return true;
                }

                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    await task.WaitAsync(
                        MaximumDelay,
                        timeProvider,
                        cancellationToken).ConfigureAwait(false);
                    return true;
                }
                catch (TimeoutException) when (!task.IsCompleted)
                {
                }
            }
        }

        var deadline = RpcDeadline.Create(timeout, timeProvider);
        while (true)
        {
            if (task.IsCompleted)
            {
                await task.ConfigureAwait(false);
                return true;
            }

            cancellationToken.ThrowIfCancellationRequested();
            var remaining = deadline.GetRemaining(timeProvider);
            if (remaining == TimeSpan.Zero)
                return false;
            var slice = remaining > MaximumDelay ? MaximumDelay : remaining;
            try
            {
                await task.WaitAsync(slice, timeProvider, cancellationToken).ConfigureAwait(false);
                return true;
            }
            catch (TimeoutException)
            {
                if (task.IsCompleted)
                {
                    await task.ConfigureAwait(false);
                    return true;
                }
                if (deadline.IsExpired(timeProvider))
                    return false;
            }
        }
    }

    internal static async ValueTask<bool> WaitAsync(
        SemaphoreSlim semaphore,
        RpcDeadline deadline,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(semaphore);
        ArgumentNullException.ThrowIfNull(timeProvider);
        while (true)
        {
            if (deadline.IsExpired(timeProvider))
                return false;

            var timeout = deadline.GetRemaining(timeProvider);
            var slice = timeout > MaximumDelay ? MaximumDelay : timeout;
            using var waitCancellation =
                CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var waitTask = semaphore.WaitAsync(waitCancellation.Token);
            try
            {
                await waitTask.WaitAsync(slice, timeProvider, cancellationToken).ConfigureAwait(false);
                return true;
            }
            catch (TimeoutException)
            {
                waitCancellation.Cancel();
                try
                {
                    await waitTask.ConfigureAwait(false);
                    if (!deadline.IsExpired(timeProvider))
                        return true;

                    // The timeout won, but the semaphore was released before the
                    // cancellation reached its waiter. Return that permit so an
                    // expired capacity wait cannot steal a later caller's slot.
                    semaphore.Release();
                    return false;
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                }
                if (deadline.IsExpired(timeProvider))
                    return false;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                if (!deadline.IsExpired(timeProvider))
                    throw;

                waitCancellation.Cancel();
                try
                {
                    await waitTask.ConfigureAwait(false);
                    semaphore.Release();
                }
                catch (OperationCanceledException)
                {
                }
                return false;
            }
        }
    }



    internal static async ValueTask<bool> WaitAsync(
        SemaphoreSlim semaphore,
        TimeSpan timeout,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(semaphore);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentOutOfRangeException.ThrowIfLessThan(timeout, TimeSpan.Zero);
        cancellationToken.ThrowIfCancellationRequested();
        if (semaphore.Wait(0))
            return true;
        if (timeout == TimeSpan.Zero)
            return false;
        return await WaitAsync(
            semaphore,
            RpcDeadline.Create(timeout, timeProvider),
            timeProvider,
            cancellationToken).ConfigureAwait(false);
    }
}
