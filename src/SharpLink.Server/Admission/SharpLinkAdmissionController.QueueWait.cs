using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading.RateLimiting;

namespace SharpLink.Server;

internal sealed partial class SharpLinkAdmissionController
{
    internal void GrantConcurrencyWaitersAfterTargetCommit()
    {
        foreach (var binding in _ruleStateBindings)
            binding.ConcurrencyState?.GrantWaitersAfterTargetCommit();
        _partitions?.GrantConcurrencyWaitersAfterTargetCommit();
    }

    // Immediate rejections never expose an invocation token. Once admission
    // waits, use the same source for pre-admission streams and the handler.
    private CancellationToken BeginQueuedInvocation(
        ServerCallCancellationState deferredInvocation, AdmissionRequest? request, int retainedBytes)
    {
        try { return deferredInvocation.BeginDeferredAdmissionCancellation(); }
        catch
        {
            // The queue wait does not own these resources until it starts.
            try { _kernel.ReleaseQueue(retainedBytes); }
            finally { request?.Dispose(); }
            throw;
        }
    }

    private ValueTask<AdmissionDecision> WaitForAdmissionAsync(
        AdmissionRequest request, AdmissionLimiterSlot failedSlot, int retainedBytes, RpcDeadline deadline,
        CancellationToken caller, ServerCallCancellationState? deferredCaller = null)
        => WaitForAdmissionCoreAsync(new AdmissionQueueWait(this, request, failedSlot, retainedBytes, caller),
            deadline, !caller.CanBeCanceled ? deferredCaller : null);

    // Dispatch consumes the decision once. Only pool its suspended frame;
    // retire the queue charge and cancellation links in finally, before publication.
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private static async ValueTask<AdmissionDecision> WaitForAdmissionCoreAsync(
        AdmissionQueueWait wait, RpcDeadline deadline, ServerCallCancellationState? deferredCaller)
    {
        try
        {
            wait.Arm(deadline, deferredCaller);
            while (true)
            {
                RateLimitLease lease;
                try
                {
                    lease = await wait.AcquireAsync().ConfigureAwait(false);
                }
                catch (OperationCanceledException exception)
                {
                    if (wait.TryMapCancellation(exception.CancellationToken, out var canceled))
                        return canceled;
                    throw;
                }

                if (wait.TryComplete(lease, out var decision))
                    return decision;
            }
        }
        finally
        {
            if (wait.QueueReleaseForTests is { } probe)
            {
                try { await probe(false).ConfigureAwait(false); }
                finally { wait.Release(); }
                await probe(true).ConfigureAwait(false);
            }
            else
                wait.Release();
        }
    }

    private ValueTask<AdmissionDecision> PublishSingleNativeWait(
        AdmissionLimiterSlot failedSlot, int retainedBytes, RpcDeadline deadline,
        CancellationToken caller, ServerCallCancellationLease logicalOwner)
    {
        var wait = new AdmissionQueueWait(this, request: null, failedSlot, retainedBytes, caller);
        ValueTask<RateLimitLease> pending;
        try
        {
            // This is reached only after queue budget has been reserved. No-token
            // deferred calls are explicitly selected by the plain request dispatch.
            var deferredCaller = !caller.CanBeCanceled && CanDeferPlainUnaryQueueCancellation
                ? logicalOwner.State : null;
            wait.Arm(deadline, deferredCaller);
            if (failedSlot.Limiter is ResizableConcurrencyState concurrency)
                return RentPublisher(ref _concurrencyPublishers).Start(wait, concurrency, logicalOwner);
            pending = wait.AcquireAsync();
        }
        catch (Exception exception)
        {
            return ConsumeReadyAsValueTask(wait, default, exception);
        }

        if (pending.IsCompleted)
            return ConsumeReadyAsValueTask(wait, pending, logicalOwner: logicalOwner);
        return RentPublisher(ref _ratePublishers).Start(wait, pending, logicalOwner);
    }

    private static async ValueTask<AdmissionDecision> ConsumeReadyAsValueTask(
        AdmissionQueueWait wait, ValueTask<RateLimitLease> pending, Exception? startupFailure = null,
        ServerCallCancellationLease logicalOwner = default)
    {
        // Preserve the controller's faulted/canceled receipt for a synchronous outcome.
        await ValueTask.CompletedTask.ConfigureAwait(false);
        return ConsumeReadyWait(wait, pending, startupFailure, logicalOwner);
    }

    private static AdmissionDecision ConsumeReadyWait(
        AdmissionQueueWait wait, ValueTask<RateLimitLease> pending, Exception? startupFailure = null,
        ServerCallCancellationLease logicalOwner = default, bool canceledWait = false)
    {
        try
        {
            if (!wait.IsArmed)
                ExceptionDispatchInfo.Throw(startupFailure!);

            if (canceledWait)
            {
                // The FIFO can only be canceled by this wait's private token.
                // Draining and timeout have ordinary decisions. Only a caller
                // cancellation that escapes admission needs an exception.
                var token = wait.WaitToken;
                if (wait.TryMapCancellation(token, out var mapped))
                    return mapped;
                throw new TaskCanceledException(null, null, token);
            }

            RateLimitLease lease;
            try
            {
                if (startupFailure is not null)
                    ExceptionDispatchInfo.Throw(startupFailure);
                System.Diagnostics.Debug.Assert(pending.IsCompleted);
                lease = pending.GetAwaiter().GetResult();
            }
            catch (OperationCanceledException exception)
            {
                if (wait.TryMapCancellation(exception.CancellationToken, out var canceled))
                    return canceled;
                throw;
            }

            if (wait.TryComplete(lease, out var decision, logicalOwner))
                return decision;

            throw new InvalidOperationException("A single-slot rate wait must settle its admission.");
        }
        finally
        {
            try { wait.Release(); }
            catch
            {
                // A failed teardown must not leave an unpublished logical
                // count attached to the call (or to a reused generation).
                if (wait.HasBoundLogicalPermit && logicalOwner.TryAcquire())
                {
                    try { logicalOwner.State.ReleaseBoundLogicalAdmission(); }
                    finally { logicalOwner.ReleaseUse(); }
                }
                throw;
            }
        }
    }

    private struct AdmissionQueueWait(
        SharpLinkAdmissionController owner, AdmissionRequest? request, AdmissionLimiterSlot failedSlot,
        int retainedBytes, CancellationToken caller)
    {
        private AdmissionLimiterSlot _failedSlot = failedSlot;
        private long _started;
        private CancellationTokenSource? _timeoutCancellation;
        private CancellationTokenSource? _waitCancellation;
        private AdmissionLease? _acceptedLease;
        private RpcDeadline _waitDeadline;
        private bool _deadlineLimitsWait;

        internal readonly Func<bool, Task>? QueueReleaseForTests => owner._kernel.QueueReleaseForTests;
        internal readonly bool IsArmed => _waitCancellation is not null;
        internal readonly CancellationToken WaitToken => _waitCancellation!.Token;
        internal bool HasBoundLogicalPermit { get; private set; }

        private readonly bool IsCallerCanceled
            => caller.IsCancellationRequested ||
               (_waitCancellation is SystemAdmissionQueueCancellation systemWait && systemWait.IsDeferredCallerCanceled);

        internal void Arm(RpcDeadline deadline, ServerCallCancellationState? deferredCaller = null)
        {
            // The queue charge belongs to this wait before the clock or timer can fault.
            _started = owner._timeProvider.GetTimestamp();
            var frequency = owner._timeProvider.TimestampFrequency;
            var queueDeadline = RpcDeadline.Create(owner._maxQueueDelay, _started, frequency);
            // Compare both limits at queue entry. A later sample can shorten
            // the timer delay, but must not change which limit expires first.
            _deadlineLimitsWait = deadline.HasValue &&
                deadline.GetRemainingAt(_started, frequency) <= owner._maxQueueDelay;
            _waitDeadline = _deadlineLimitsWait ? deadline : queueDeadline;
            var waitDelay = _waitDeadline.GetRemaining(owner._timeProvider);
            if (waitDelay > TimeSpan.Zero && ReferenceEquals(owner._timeProvider, TimeProvider.System))
            {
                var systemWait = owner._kernel.RentQueueCancellation();
                systemWait.Arm(waitDelay, caller, owner._kernel.DrainingToken, deferredCaller);
                _waitCancellation = systemWait;
                return;
            }

            if (deferredCaller is not null)
                caller = deferredCaller.BeginDeferredAdmissionCancellation();
            _timeoutCancellation = waitDelay <= TimeSpan.Zero
                ? new CancellationTokenSource()
                : new CancellationTokenSource(waitDelay, owner._timeProvider);
            if (waitDelay <= TimeSpan.Zero)
                _timeoutCancellation.Cancel();
            _waitCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                caller, owner._kernel.DrainingToken, _timeoutCancellation.Token);
        }

        internal readonly ValueTask<RateLimitLease> AcquireAsync()
            => _failedSlot.Limiter is ResizableConcurrencyState concurrency
                ? concurrency.AcquireAsyncForAdmission(
                    request?.TracksConcurrencyTargetVersion ?? false,
                    _waitCancellation!.Token,
                    useReservedSentinel: request is null && concurrency.IsOwnedBy(owner._kernel))
                : _failedSlot.Limiter is AdmissionRateState rate
                    ? rate.AcquireAsyncForAdmission(_waitCancellation!.Token)
                    : _failedSlot.Limiter.AcquireAsync(1, _waitCancellation!.Token);

        internal readonly bool TryMapCancellation(CancellationToken token, out AdmissionDecision decision)
        {
            var callerCanceled = IsCallerCanceled;
            if (owner._kernel.IsDraining && !callerCanceled)
            {
                decision = _waitDeadline.IsExpired(owner._timeProvider)
                    ? RejectExpiredAdmissionWait(_failedSlot, _deadlineLimitsWait)
                    : AdmissionDecision.Reject("draining", SharpLinkErrorCode.Unavailable);
                return true;
            }
            if (callerCanceled)
            {
                if (_waitDeadline.IsExpired(owner._timeProvider))
                {
                    decision = RejectExpiredAdmissionWait(_failedSlot, _deadlineLimitsWait);
                    return true;
                }
                decision = default;
                return false;
            }
            if (_timeoutCancellation?.IsCancellationRequested ??
                (_waitCancellation is { IsCancellationRequested: true } wait &&
                    token == wait.Token))
            {
                decision = RejectExpiredAdmissionWait(_failedSlot, _deadlineLimitsWait);
                return true;
            }

            decision = default;
            return false;
        }

        private readonly void DisposeWaitedLease(RateLimitLease waitedLease)
        {
            if (ReferenceEquals(waitedLease, ResizableConcurrencyState.ReservedPermitSentinel))
                ((ResizableConcurrencyState)_failedSlot.Limiter).ReleaseReservedPermit();
            else
                waitedLease.Dispose();
        }

        internal bool TryComplete(
            RateLimitLease waitedLease, out AdmissionDecision decision, ServerCallCancellationLease logicalOwner = default)
        {
            bool expired;
            try
            {
                expired = _waitDeadline.IsExpired(owner._timeProvider);
            }
            catch
            {
                // The limiter has returned ownership, but the request has not taken it yet.
                DisposeWaitedLease(waitedLease);
                throw;
            }

            if (expired)
            {
                DisposeWaitedLease(waitedLease);
                decision = RejectExpiredAdmissionWait(_failedSlot, _deadlineLimitsWait);
                return true;
            }
            if (owner._kernel.IsDraining)
            {
                DisposeWaitedLease(waitedLease);
                decision = AdmissionDecision.Reject("draining", SharpLinkErrorCode.Unavailable);
                return true;
            }
            if (IsCallerCanceled)
            {
                DisposeWaitedLease(waitedLease);
                caller.ThrowIfCancellationRequested();
                throw new OperationCanceledException();
            }
            if (!waitedLease.IsAcquired)
            {
                DisposeWaitedLease(waitedLease);
                decision = AdmissionDecision.Reject(_failedSlot.Reason, _failedSlot.Scope);
                return true;
            }

            if (ReferenceEquals(waitedLease, ResizableConcurrencyState.ReservedPermitSentinel))
            {
                var concurrency = (ResizableConcurrencyState)_failedSlot.Limiter;
                if (logicalOwner.TryAcquire())
                {
                    try
                    {
                        logicalOwner.State.BindConcurrencyAdmission(concurrency);
                        HasBoundLogicalPermit = true;
                        decision = AdmissionDecision.AcceptBoundLogicalPermit();
                        return true;
                    }
                    catch
                    {
                        concurrency.ReleaseReservedPermit();
                        throw;
                    }
                    finally { logicalOwner.ReleaseUse(); }
                }

                try
                {
                    _acceptedLease = new AdmissionLease(owner._kernel, concurrency, partition: null);
                }
                catch
                {
                    concurrency.ReleaseReservedPermit();
                    throw;
                }
                decision = AdmissionDecision.Accept(_acceptedLease);
                return true;
            }

            // Only the detached single-native wait supplies a call owner.
            // Its singleton grant has no physical lease to dispose; the rate
            // debit has already happened. Other grants keep their existing lease.
            if (ReferenceEquals(waitedLease, AdmissionRateLeases.Acquired))
            {
                if (logicalOwner.TryAcquire())
                {
                    try
                    {
                        logicalOwner.State.BindLogicalAdmission(owner._kernel);
                        HasBoundLogicalPermit = true;
                        decision = AdmissionDecision.AcceptBoundLogicalPermit();
                        return true;
                    }
                    finally { logicalOwner.ReleaseUse(); }
                }

                if (request is null)
                {
                    _acceptedLease = new AdmissionLease(owner._kernel, waitedLease, partition: null);
                    decision = AdmissionDecision.Accept(_acceptedLease);
                    return true;
                }
            }

            if (request is null)
            {
                _acceptedLease = new AdmissionLease(owner._kernel, waitedLease, partition: null);
                decision = AdmissionDecision.Accept(_acceptedLease);
                return true;
            }

            if (request.TryAcquireUsing(
                    owner._kernel, _failedSlot.Limiter, waitedLease, out _acceptedLease, out _failedSlot))
            {
                decision = AdmissionDecision.Accept(_acceptedLease!);
                return true;
            }

            decision = default;
            return false;
        }

        internal readonly void Release()
        {
            Exception? releaseFailure = null;
            try
            {
                using var timeoutToDispose = _timeoutCancellation;
                try
                {
                    if (_waitCancellation is SystemAdmissionQueueCancellation systemWait)
                        systemWait.Release(owner._kernel);
                    else
                        _waitCancellation?.Dispose();
                }
                finally
                {
                    try
                    {
                        owner._kernel.ReleaseQueue(retainedBytes);
                        if (_waitCancellation is not null)
                        {
                            TimeSpan elapsed;
                            try
                            {
                                elapsed = owner._timeProvider.GetElapsedTime(_started);
                            }
                            catch (Exception exception) when (_acceptedLease is not null)
                            {
                                releaseFailure = exception;
                                throw;
                            }

                            SharpLinkTelemetry.RecordAdmissionQueueDuration(elapsed);
                        }
                    }
                    finally
                    {
                        request?.Dispose();
                    }
                }
            }
            catch (Exception) when (_waitCancellation is null)
            {
                // Initialization is already faulting. Keep that original fault.
            }
            catch (Exception exception) when (_acceptedLease is not null)
            {
                // Disposing a user timer can fault after acceptance, too.
                // A prior duration sampling failure remains the primary error.
                releaseFailure ??= exception;
            }
            finally
            {
                if (releaseFailure is not null)
                {
                    // The fault prevents the pending return from publishing this lease.
                    try { _acceptedLease!.Dispose(); }
                    finally { ExceptionDispatchInfo.Throw(releaseFailure); }
                }
            }
        }
    }
}
