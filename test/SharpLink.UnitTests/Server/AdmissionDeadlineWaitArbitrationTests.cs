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

    private sealed class FailingTimerProvider : TimeProvider
    {
        private readonly ManualTimeProvider _clock = new();
        private int _failNextArm;
        internal InvalidOperationException Failure { get; } = new("queue timer factory failure");
        internal int ActiveTimers => _clock.ActiveTimerCount;
        internal void FailNextArm() => Volatile.Write(ref _failNextArm, 1);
        public override long TimestampFrequency => _clock.TimestampFrequency;
        public override long GetTimestamp() => _clock.GetTimestamp();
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
