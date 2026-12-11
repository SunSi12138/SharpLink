using System.IO;
using System.Reflection;
using SharpLink.Server;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.UnitTests.Server;

public sealed partial class AdmissionControlTests
{
    [Test]
    public async Task Temporary1221ImmediateConcurrencyReserveAllocation()
    {
        var useRaw = string.Equals(Environment.GetEnvironmentVariable("SHARPLINK_RESERVED"), "1",
            StringComparison.Ordinal);
        var slotField = typeof(AdmissionLease).GetField("_singleResource",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var options = new SharpLinkAdmissionControlOptions
        {
            MaxQueuedCalls = 2,
            MaxQueuedBytes = 128,
            MaxQueueDelay = TimeSpan.FromSeconds(3)
        };
        options.Global.UseConcurrency(1);
        await using var controller = SharpLinkAdmissionController.Create(options, [], new ManualTimeProvider());
        var context = CreateContext();

        var first = await controller.AcquireAsync(context, 16, allowQueue: false, CancellationToken.None);
        Ensure(first.IsAcquired && controller.ActivePermits == 1, "initial physical and logical permit");
        Ensure((slotField.GetValue(first.Lease) is ResizableConcurrencyState) == useRaw,
            "the exact immediate receipt must actually take the designated physical path");

        var queued = controller.AcquireAsync(context, 32, allowQueue: true, CancellationToken.None);
        Ensure(!queued.IsCompleted && controller.QueuedCalls == 1 && controller.QueuedBytes == 32,
            "real FIFO waiter not yet granted");
        var immediateRejected = await controller.AcquireAsync(context, 16, allowQueue: false, CancellationToken.None);
        Ensure(!immediateRejected.IsAcquired && controller.ActivePermits == 1 && controller.QueuedCalls == 1,
            "an immediate request cannot steal the held or queued permit");
        first.Lease!.Dispose();
        first.Lease.Dispose();
        var queueGrant = await queued;
        Ensure(queueGrant.IsAcquired && slotField.GetValue(queueGrant.Lease) is not ResizableConcurrencyState &&
            controller.ActivePermits == 1 && controller.QueuedCalls == 0 && controller.QueuedBytes == 0,
            "the actual queued grant retains its existing receipt and accounting");

        var draining = controller.AcquireAsync(context, 48, allowQueue: true, CancellationToken.None);
        Ensure(!draining.IsCompleted && controller.QueuedCalls == 1, "real pending stop witness");
        controller.StopAccepting();
        var stopped = await draining;
        Ensure(!stopped.IsAcquired && stopped.Reason == "draining" && controller.ActivePermits == 1 &&
            controller.QueuedCalls == 0 && controller.QueuedBytes == 0,
            "Stop must reject queued work but not steal the actual granted permit");
        queueGrant.Lease!.Dispose();
        queueGrant.Lease.Dispose();
        Ensure(controller.ActivePermits == 0, "each physical/logical grant was returned exactly once");

        var immediateOptions = new SharpLinkAdmissionControlOptions();
        immediateOptions.Global.UseConcurrency(1);
        await using var immediateController = SharpLinkAdmissionController.Create(immediateOptions, []);
        const int measured = 131_072;
        for (var i = 0; i < 16_384; i++) TickImmediate1221ForProbe(immediateController, context);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < measured; i++) TickImmediate1221ForProbe(immediateController, context);
        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Ensure(immediateController.ActivePermits == 0 && immediateController.QueuedCalls == 0 &&
            immediateController.QueuedBytes == 0, "allocation plateaus fully drained");
        File.WriteAllText(Environment.GetEnvironmentVariable("SHARPLINK_RECEIPT")!,
            $"IMMEDIATE_RECEIPT raw={useRaw} calls={measured} allocated_bytes={bytes}");
    }

    private static void TickImmediate1221ForProbe(SharpLinkAdmissionController controller, SharpLinkAdmissionContext context)
    {
        var next = controller.AcquireAsync(context, 16, allowQueue: false, CancellationToken.None);
        if (!next.IsCompletedSuccessfully)
            throw new InvalidOperationException("The measurement must never wait.");
        var result = next.Result;
        if (!result.IsAcquired)
            throw new InvalidOperationException("The measured single slot unexpectedly rejected.");
        result.Lease!.Dispose();
    }
}