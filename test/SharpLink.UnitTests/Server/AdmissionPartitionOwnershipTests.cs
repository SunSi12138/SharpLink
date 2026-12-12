using System.Collections.Generic;
using System.Threading;
using System.Threading.RateLimiting;
using SharpLink.Abstractions;
using SharpLink.Server;

namespace SharpLink.UnitTests.Server;

public sealed class AdmissionPartitionOwnershipTests
{
    [Test]
    public async Task RequestAndLeaseShouldReleasePartitionEntryExactlyOnce()
    {
        var partitionOptions = new SharpLinkPartitionAdmissionOptions
        {
            MaxPartitions = 1,
            IdleTimeout = TimeSpan.FromMinutes(1)
        };
        partitionOptions.UseConcurrency(1);
        using var pool = new AdmissionPartitionPool(
            _ => "hot",
            partitionOptions,
            queueLimit: 0,
            TimeProvider.System);
        var context = new SharpLinkAdmissionContext(
            1, 2, RpcMethodKind.Unary, "issue-305-test", null, null);

        var ownerOptions = new SharpLinkAdmissionControlOptions();
        ownerOptions.Global.UseConcurrency(1);
        await using var owner = SharpLinkAdmissionController.Create(ownerOptions, []);

        var firstEntry = pool.TryPin(context, pool.CurrentPolicyForBinding)!;
        Ensure(firstEntry.Entry!.References == 1, "first partition reference acquired");
        var slots = new AdmissionLimiterSlot[firstEntry.Runtime.SlotCount];
        var count = 0;
        firstEntry.Runtime.AppendTo(slots, ref count);
        using var firstRequest = new AdmissionRequest(slots, count, firstEntry);
        Ensure(firstRequest.TryAcquire(owner, out var firstLease, out _),
            "first request should acquire the partition limiter");

        firstRequest.Dispose();
        Ensure(firstEntry.Entry!.References == 1,
            "successful request transfers rather than releases partition ownership");

        var secondEntry = pool.TryPin(context, pool.CurrentPolicyForBinding)!;
        Ensure(ReferenceEquals(firstEntry.Runtime, secondEntry.Runtime), "same key should reuse the entry runtime");
        Ensure(firstEntry.Entry!.References == 2, "second request adds one partition reference");
        var secondSlots = new AdmissionLimiterSlot[secondEntry.Runtime.SlotCount];
        count = 0;
        secondEntry.Runtime.AppendTo(secondSlots, ref count);
        using var secondRequest = new AdmissionRequest(secondSlots, count, secondEntry);
        Ensure(!secondRequest.TryAcquire(owner, out _, out _),
            "second request should reject while the first concurrency permit is active");

        secondRequest.Dispose();
        secondRequest.Dispose();
        Ensure(firstEntry.Entry!.References == 1,
            "rejected request releases its partition reference exactly once");

        firstLease!.Dispose();
        firstLease.Dispose();
        Ensure(firstEntry.Entry!.References == 0,
            "admitted lease releases its transferred partition reference exactly once");

        await VerifyClockFailureDoesNotStallFinalPermitDrainAsync();
        await VerifyFailedRetirementReturnsUnpublishedPinAsync();
        await VerifyPartitionOnlyQueueRetainsExactlyOneOwnerAsync();
    }

    private static async Task VerifyPartitionOnlyQueueRetainsExactlyOneOwnerAsync()
    {
        var options = new SharpLinkAdmissionControlOptions
        {
            MaxQueuedCalls = 1,
            MaxQueuedBytes = 128,
            MaxQueueDelay = TimeSpan.FromSeconds(5)
        };
        options.UsePartition(_ => "only", partition =>
        {
            partition.MaxPartitions = 1;
            partition.UseConcurrency(1);
        });
        var context = new SharpLinkAdmissionContext(1, 2, RpcMethodKind.Unary, "connection", null, null);
        await using var controller = SharpLinkAdmissionController.Create(options, []);
        using var held = (await controller.AcquireAsync(context, 1, allowQueue: false, CancellationToken.None)).Lease
            ?? throw new InvalidOperationException("A fresh partition must grant its first permit.");
        var denied = await controller.AcquireAsync(context, 1, allowQueue: false, CancellationToken.None);
        Ensure(!denied.IsAcquired && denied.Reason == "concurrency" && controller.ActivePermits == 1 &&
               controller.QueuedCalls == 0, "a direct denial cannot steal the held permit or reserve a queue slot");

        var pending = controller.AcquireAsync(context, 64, allowQueue: true, CancellationToken.None);
        Ensure(!pending.IsCompleted && controller.QueuedCalls == 1 && controller.QueuedBytes == 64,
            "a failed partition attempt can still link the original tracked request");
        held.Dispose();
        using var granted = (await pending.AsTask().WaitAsync(TimeSpan.FromSeconds(5))).Lease
            ?? throw new InvalidOperationException("The queued request must acquire the released partition permit.");
        Ensure(controller.ActivePermits == 1 && controller.QueuedCalls == 0 && controller.QueuedBytes == 0,
            "the formerly queued call holds the only permit and leaves no queued accounting");
        held.Dispose();
        Ensure(controller.ActivePermits == 1, "re-disposing the direct owner cannot release a later queued grant");
        granted.Dispose();
        Ensure(controller.ActivePermits == 0, "the last raw pin and logical permit both leave the owner");
    }

    private static async Task VerifyClockFailureDoesNotStallFinalPermitDrainAsync()
    {
        var clock = new ManualTimeProvider();
        var options = new SharpLinkAdmissionControlOptions();
        options.UsePartition(
            _ => "hot",
            partition =>
            {
                partition.MaxPartitions = 1;
                partition.IdleTimeout = TimeSpan.FromMinutes(1);
                partition.UseConcurrency(1);
            });
        var controller = SharpLinkAdmissionController.Create(options, [], clock);
        var context = new SharpLinkAdmissionContext(1, 2, RpcMethodKind.Unary, "connection", null, null);
        var lease = (await controller.AcquireAsync(context, 1, allowQueue: false, CancellationToken.None)).Lease
            ?? throw new InvalidOperationException("The test must hold a real partition permit.");
        Ensure(controller.ActivePermits == 1, "one accepted partition permit must be counted");

        var drain = controller.DisposeAsync().AsTask();
        Ensure(!drain.IsCompleted, "the kernel must wait for the final active permit");
        var fault = clock.FailNextTimestamp();
        Exception? observed = null;
        try
        {
            lease.Dispose();
        }
        catch (InvalidOperationException exception)
        {
            observed = exception;
        }
        var activeAfterFailure = controller.ActivePermits;
        lease.Dispose();
        var activeAfterRepeat = controller.ActivePermits;
        // Keep the stock regression diagnostic finite: repair only its leaked
        // bookkeeping after both observations, never on the corrected path.
        if (activeAfterRepeat == 1)
            controller.Kernel.OnLeaseDisposed();
        await drain.WaitAsync(TimeSpan.FromSeconds(5));

        Ensure(ReferenceEquals(observed, fault), "partition cleanup must propagate the original clock fault");
        Ensure(activeAfterFailure == 0 && activeAfterRepeat == 0,
            "faulting partition cleanup must release active permit accounting exactly once");
    }

    private static async Task VerifyFailedRetirementReturnsUnpublishedPinAsync()
    {
        var clock = new RetirementFaultClock();
        var idleTimeout = TimeSpan.FromSeconds(1);
        var partitionOptions = new SharpLinkPartitionAdmissionOptions
        {
            MaxPartitions = 1,
            IdleTimeout = idleTimeout
        };
        partitionOptions.UseTokenBucket(rate =>
        {
            rate.TokenLimit = 1;
            rate.TokensPerPeriod = 1;
            rate.ReplenishmentPeriod = TimeSpan.FromHours(1);
        });
        using var pool = new AdmissionPartitionPool(static context => context.ConnectionId, partitionOptions, clock);
        var oldKey = new SharpLinkAdmissionContext(1, 2, RpcMethodKind.Unary, "retiring", null, null);
        var newKey = new SharpLinkAdmissionContext(1, 2, RpcMethodKind.Unary, "new", null, null);
        var finalKey = new SharpLinkAdmissionContext(1, 2, RpcMethodKind.Unary, "final", null, null);

        var oldPin = pool.TryPin(oldKey, pool.CurrentPolicyForBinding);
        var rate = oldPin?.Runtime.RateState ??
            throw new InvalidOperationException("The old partition must own a rate state.");
        using var spent = rate.AttemptAcquire(1);
        using var cancel = new CancellationTokenSource();
        var pending = rate.AcquireAsync(1, cancel.Token).AsTask();
        Ensure(spent.IsAcquired && !pending.IsCompleted && clock.TimersCreated == 1,
            "the retiring partition must have a real pending rate waiter and a timer");
        cancel.Cancel();
        try
        {
            using var unexpected = await pending.WaitAsync(TimeSpan.FromSeconds(5));
            throw new InvalidOperationException("The old rate waiter should be canceled.");
        }
        catch (OperationCanceledException exception) when (exception.CancellationToken == cancel.Token)
        {
        }
        AdmissionPartitionRuntimeGeneration.ReleasePin(ref oldPin);

        clock.Advance(idleTimeout);
        var retirementFault = clock.FailNextTimerDisposal();
        Exception? observed = null;
        try
        {
            var unexpected = pool.TryPin(newKey, pool.CurrentPolicyForBinding);
            AdmissionPartitionRuntimeGeneration.ReleasePin(ref unexpected);
        }
        catch (InvalidOperationException exception)
        {
            observed = exception;
        }
        Ensure(ReferenceEquals(observed, retirementFault),
            "the retirement failure must win over the unpublished pin's clock failure");

        // The failed rollback sample must not start the new entry's idle
        // interval. Its successful next sample does, once its pin is gone.
        clock.Advance(idleTimeout);
        var blocked = pool.TryPin(finalKey, pool.CurrentPolicyForBinding);
        Ensure(blocked is null, "reclamation must wait a full idle window after clock recovery");
        clock.Advance(idleTimeout);
        var recovered = pool.TryPin(finalKey, pool.CurrentPolicyForBinding);
        Ensure(recovered is not null, "the never-returned pin must not occupy partition capacity");
        AdmissionPartitionRuntimeGeneration.ReleasePin(ref recovered);
    }

    [Test]
    public async Task MultiSlotPartialAcquireShouldRollbackAndReleasePartitionExactlyOnce()
    {
        var idleTimeout = TimeSpan.FromTicks(10);
        var time = new ManualTimeProvider();
        var key = "hot";
        var partitionOptions = new SharpLinkPartitionAdmissionOptions
        {
            MaxPartitions = 1,
            IdleTimeout = idleTimeout
        };
        partitionOptions.UseConcurrency(1);
        using var pool = new AdmissionPartitionPool(
            _ => key,
            partitionOptions,
            queueLimit: 0,
            time);
        var context = new SharpLinkAdmissionContext(
            1, 2, RpcMethodKind.Unary, "issue-305-partial-rollback", null, null);

        var ownerOptions = new SharpLinkAdmissionControlOptions();
        ownerOptions.Global.UseConcurrency(1);
        await using var owner = SharpLinkAdmissionController.Create(ownerOptions, []);

        var heldEntry = pool.TryPin(context, pool.CurrentPolicyForBinding)!;
        var heldSlots = new AdmissionLimiterSlot[heldEntry.Runtime.SlotCount];
        var count = 0;
        heldEntry.Runtime.AppendTo(heldSlots, ref count);
        using var heldRequest = new AdmissionRequest(heldSlots, count, heldEntry);
        Ensure(heldRequest.TryAcquire(owner, out var heldLease, out _),
            "setup request should hold the partition concurrency permit");
        heldRequest.Dispose();
        Ensure(heldEntry.Entry!.References == 1,
            "setup ownership should transfer to its admitted lease");

        var candidateEntry = pool.TryPin(context, pool.CurrentPolicyForBinding)!;
        Ensure(ReferenceEquals(heldEntry.Runtime, candidateEntry.Runtime), "same key should reuse the resident runtime");
        Ensure(candidateEntry.Entry!.References == 2,
            "candidate request should own a second partition reference before slot acquisition");

        using var upstream = new TrackingRateLimiter();
        var candidateSlots = new AdmissionLimiterSlot[1 + candidateEntry.Runtime.SlotCount];
        candidateSlots[0] = new AdmissionLimiterSlot(
            upstream,
            "global",
            "concurrency",
            RetainOnFailure: false);
        count = 1;
        candidateEntry.Runtime.AppendTo(candidateSlots, ref count);
        using var candidateRequest = new AdmissionRequest(candidateSlots, count, candidateEntry);

        Ensure(!candidateRequest.TryAcquire(owner, out _, out var failedSlot),
            "later partition limiter should fail while its permit is held");
        Ensure(failedSlot.Reason == "concurrency",
            "the failed downstream slot should be the partition concurrency limiter");
        Ensure(upstream.AttemptCount == 1 && upstream.LastLease?.DisposeCount == 1,
            "the earlier non-partition acquisition must be rolled back exactly once");
        Ensure(candidateEntry.Entry!.References == 2,
            "slot rollback must not separately release request-owned partition state");

        candidateRequest.Dispose();
        candidateRequest.Dispose();
        Ensure(candidateEntry.Entry!.References == 1,
            "failed multi-slot request must release its partition reference exactly once");

        heldLease!.Dispose();
        heldLease.Dispose();
        Ensure(candidateEntry.Entry!.References == 0,
            "remaining admitted lease should release the last active partition reference");

        time.Advance(idleTimeout);
        key = "replacement";
        var replacement = pool.TryPin(context, pool.CurrentPolicyForBinding);
        Ensure(replacement is not null && !ReferenceEquals(replacement, candidateEntry),
            "released partition ownership should make MaxPartitions capacity reclaimable");
        AdmissionPartitionRuntimeGeneration.ReleasePin(ref replacement);
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private sealed class TrackingRateLimiter : RateLimiter
    {
        internal int AttemptCount { get; private set; }
        internal TrackingRateLimitLease? LastLease { get; private set; }
        public override TimeSpan? IdleDuration => null;
        public override RateLimiterStatistics? GetStatistics() => null;

        protected override RateLimitLease AttemptAcquireCore(int permitCount)
        {
            _ = permitCount;
            AttemptCount++;
            return LastLease = new TrackingRateLimitLease();
        }

        protected override ValueTask<RateLimitLease> AcquireAsyncCore(
            int permitCount,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(AttemptAcquireCore(permitCount));
        }
    }

    private sealed class TrackingRateLimitLease : RateLimitLease
    {
        internal int DisposeCount { get; private set; }
        public override bool IsAcquired => true;
        public override IEnumerable<string> MetadataNames => [];

        public override bool TryGetMetadata(string metadataName, out object? metadata)
        {
            _ = metadataName;
            metadata = null;
            return false;
        }

        protected override void Dispose(bool disposing)
        {
            _ = disposing;
            DisposeCount++;
        }
    }

    private sealed class RetirementFaultClock : TimeProvider
    {
        private readonly ManualTimeProvider _clock = new();
        private InvalidOperationException? _timerFailure;
        internal int TimersCreated { get; private set; }
        public override long TimestampFrequency => _clock.TimestampFrequency;
        public override long GetTimestamp() => _clock.GetTimestamp();
        internal void Advance(TimeSpan value) => _clock.Advance(value);

        internal InvalidOperationException FailNextTimerDisposal()
            => _timerFailure = new InvalidOperationException("retiring partition timer disposal");

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            TimersCreated++;
            return new RetiringTimer(this);
        }

        private sealed class RetiringTimer(RetirementFaultClock clock) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref clock._timerFailure, null) is not { } failure)
                    return;
                clock._clock.FailNextTimestamp();
                throw failure;
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private long _timestamp;
        private InvalidOperationException? _nextTimestampFailure;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp()
        {
            if (Interlocked.Exchange(ref _nextTimestampFailure, null) is { } failure)
                throw failure;
            return Volatile.Read(ref _timestamp);
        }

        internal InvalidOperationException FailNextTimestamp()
        {
            var failure = new InvalidOperationException("partition release clock failure");
            Volatile.Write(ref _nextTimestampFailure, failure);
            return failure;
        }

        internal void Advance(TimeSpan value) =>
            Interlocked.Add(ref _timestamp, value.Ticks);
    }
}
