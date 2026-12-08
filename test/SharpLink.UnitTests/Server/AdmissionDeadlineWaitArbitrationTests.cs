using SharpLink.Server;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.UnitTests.Server;

public class AdmissionDeadlineWaitArbitrationTests
{
    [Test]
    public async Task ExpiredDeadlineShouldWinLaterCallerCancellationWithoutTimerCallback()
    {
        var timeProvider = new ManualTimeProvider();
        var options = new SharpLinkAdmissionControlOptions
        {
            MaxQueuedCalls = 1,
            MaxQueuedBytes = 1024,
            MaxQueueDelay = TimeSpan.FromSeconds(10)
        };
        options.Global.UseConcurrency(1);
        await using var controller = SharpLinkAdmissionController.Create(options, [], timeProvider);
        var context = new SharpLinkAdmissionContext(
            1,
            2,
            RpcMethodKind.Unary,
            "connection",
            authenticationContext: null,
            metadata: null);
        var first = await controller.AcquireAsync(
            context,
            retainedBytes: 1,
            allowQueue: true,
            CancellationToken.None);
        Ensure(first.IsAcquired, "the first call must hold the admission permit");

        using var callerCancellation = new CancellationTokenSource();
        var deadline = RpcDeadline.Create(TimeSpan.FromSeconds(5), timeProvider);
        var pending = controller.AcquireAsync(
            context,
            retainedBytes: 64,
            allowQueue: true,
            deadline,
            callerCancellation.Token);
        Ensure(!pending.IsCompleted, "the second call must be blocked in admission");

        timeProvider.AdvanceWithoutRunningTimers(TimeSpan.FromSeconds(5));
        callerCancellation.Cancel();

        var rejected = await pending;
        Ensure(!rejected.IsAcquired &&
               rejected.ErrorCode == SharpLinkErrorCode.DeadlineExceeded &&
               rejected.Reason == "deadline",
            "the expired frozen deadline must win over later caller cancellation");
        Ensure(controller.QueuedCalls == 0 && controller.QueuedBytes == 0,
            "deadline arbitration must release all admission queue accounting");
        Ensure(controller.ActivePermits == 1,
            "deadline arbitration must not steal the permit held by the first call");

        first.Lease!.Dispose();
        Ensure(controller.ActivePermits == 0,
            "disposing the first admission lease must release the final permit");

        await VerifyTimerArmFailureDoesNotKeepTheQueueSlotAsync();
        await VerifyClockFailuresDoNotStrandAPartitionAsync();
    }

    private static async Task VerifyTimerArmFailureDoesNotKeepTheQueueSlotAsync()
    {
        var provider = new FailingTimerProvider();
        var options = new SharpLinkAdmissionControlOptions
        {
            MaxQueuedCalls = 1,
            MaxQueuedBytes = 128,
            MaxQueueDelay = TimeSpan.FromSeconds(5)
        };
        options.Global.UseConcurrency(1);
        await using var controller = SharpLinkAdmissionController.Create(options, [], provider);
        var context = new SharpLinkAdmissionContext(1, 2, RpcMethodKind.Unary, "connection", null, null);
        using var holder = (await controller.AcquireAsync(context, 1, allowQueue: true, CancellationToken.None)).Lease
            ?? throw new InvalidOperationException("The original holder must occupy the permit.");

        provider.FailNextArm();
        try
        {
            _ = await controller.AcquireAsync(context, 64, allowQueue: true, CancellationToken.None);
            throw new InvalidOperationException("The scripted queue timer arm must fail.");
        }
        catch (InvalidOperationException exception) when (ReferenceEquals(provider.Failure, exception)) { }

        int queued = controller.QueuedCalls;
        long retained = controller.QueuedBytes;
        int permits = controller.ActivePermits;
        // On the regressed path only, undo the one known test charge after
        // sampling so controller teardown can report the assertion, not time out.
        if (queued == 1 && retained == 64)
            controller.Kernel.ReleaseQueue(64);
        Ensure(queued == 0 && retained == 0 && permits == 1,
            $"a failed wait arm retained queue state: calls={queued}, bytes={retained}, permits={permits}");

        var recovery = controller.AcquireAsync(context, 32, allowQueue: true, CancellationToken.None).AsTask();
        Ensure(!recovery.IsCompleted && controller.QueuedCalls == 1 && controller.QueuedBytes == 32,
            "another request must be able to use the original queue slot while the holder is still active");
        holder.Dispose();
        using (var admitted = (await recovery.WaitAsync(TimeSpan.FromSeconds(5))).Lease)
        {
            Ensure(admitted is not null && controller.ActivePermits == 1 &&
                controller.QueuedCalls == 0 && controller.QueuedBytes == 0 && provider.ActiveTimers == 0,
                "recovery must acquire the original permit and retire the real wait timer");
        }
        Ensure(controller.ActivePermits == 0, "recovery must return the final permit");
    }

    private static async Task VerifyClockFailuresDoNotStrandAPartitionAsync()
    {
        var provider = new FailingTimerProvider();
        var idleTimeout = TimeSpan.FromSeconds(5);
        string key = "B";
        var options = new SharpLinkAdmissionControlOptions
        {
            MaxQueuedCalls = 1,
            MaxQueuedBytes = 128,
            MaxQueueDelay = idleTimeout
        };
        options.Global.UseConcurrency(1);
        options.UsePartition(
            _ => key,
            partition =>
            {
                partition.MaxPartitions = 2;
                partition.IdleTimeout = idleTimeout;
                partition.UseConcurrency(1);
            });
        await using var controller = SharpLinkAdmissionController.Create(options, [], provider);
        var context = new SharpLinkAdmissionContext(1, 2, RpcMethodKind.Unary, "connection", null, null);
        (await controller.AcquireAsync(context, 1, allowQueue: false, CancellationToken.None))
            .Lease!.Dispose();
        key = "A";
        using var holder = (await controller.AcquireAsync(context, 1, allowQueue: false, CancellationToken.None))
            .Lease ?? throw new InvalidOperationException("The original partition must hold the global permit.");

        key = "B";
        provider.FailNextTwoClockReads();
        Exception? observed = null;
        try
        {
            _ = await controller.AcquireAsync(context, 64, allowQueue: true, CancellationToken.None);
        }
        catch (InvalidOperationException exception)
        {
            observed = exception;
        }

        Ensure(provider.ClockFailuresRemaining == 0 && ReferenceEquals(observed, provider.InitializationFailure),
            "both clock reads must fail, but the initialization exception instance must win");
        Ensure(controller.QueuedCalls == 0 && controller.QueuedBytes == 0 && controller.ActivePermits == 1,
            "double failure must return the queue charge without touching the original permit");

        // The first healthy sample starts the idle period. Do not reset B's state early.
        provider.Advance(idleTimeout);
        key = "C";
        var before = await controller.AcquireAsync(context, 1, allowQueue: false, CancellationToken.None);
        Ensure(before.Reason == "partition_capacity" && controller.ActivePartitions == 2,
            "the first healthy sample must not permit immediate eviction");
        provider.Advance(idleTimeout - TimeSpan.FromTicks(1));
        var justBefore = await controller.AcquireAsync(context, 1, allowQueue: false, CancellationToken.None);
        Ensure(justBefore.Reason == "partition_capacity", "the partition must retain its full idle interval");

        provider.Advance(TimeSpan.FromTicks(1));
        var replacement = await controller.AcquireAsync(context, 1, allowQueue: false, CancellationToken.None);
        Ensure(!replacement.IsAcquired && replacement.Reason == "concurrency" && replacement.Scope == "global" &&
            controller.ActivePartitions == 2 && controller.ActivePermits == 1,
            "the idle B must be evicted at equality; only A's real permit can still prevent C from running");

        holder.Dispose();
        using (var admitted = (await controller.AcquireAsync(context, 1, allowQueue: false, CancellationToken.None)).Lease)
        {
            Ensure(admitted is not null && controller.ActivePermits == 1, "C must now reuse the global permit");
        }
        Ensure(controller.ActivePermits == 0 && provider.ActiveTimers == 0,
            "the fault and recovery must not leak the permit or a wait timer");
    }

    private sealed class FailingTimerProvider : TimeProvider
    {
        private readonly ManualTimeProvider _clock = new();
        private int _failNextArm;
        private int _clockFailuresRemaining;
        internal InvalidOperationException InitializationFailure { get; } = new("queue initialization clock failure");
        internal InvalidOperationException CleanupFailure { get; } = new("partition cleanup clock failure");
        internal InvalidOperationException Failure { get; } = new("queue timer factory failure");
        internal int ActiveTimers => _clock.ActiveTimerCount;
        internal void FailNextArm() => Volatile.Write(ref _failNextArm, 1);
        public override long TimestampFrequency => _clock.TimestampFrequency;
        internal int ClockFailuresRemaining => Volatile.Read(ref _clockFailuresRemaining);
        internal void FailNextTwoClockReads() => Volatile.Write(ref _clockFailuresRemaining, 2);
        internal void Advance(TimeSpan amount) => _clock.Advance(amount);
        public override long GetTimestamp()
        {
            while (true)
            {
                var remaining = ClockFailuresRemaining;
                if (remaining == 0)
                    return _clock.GetTimestamp();
                if (Interlocked.CompareExchange(ref _clockFailuresRemaining, remaining - 1, remaining) == remaining)
                    throw remaining == 2 ? InitializationFailure : CleanupFailure;
            }
        }
        public override DateTimeOffset GetUtcNow() => _clock.GetUtcNow();
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            => Interlocked.Exchange(ref _failNextArm, 0) != 0
                ? throw Failure
                : _clock.CreateTimer(callback, state, dueTime, period);
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new Exception(message);
    }
}
