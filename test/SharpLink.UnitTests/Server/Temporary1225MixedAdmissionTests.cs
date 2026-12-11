using System.Diagnostics;
using System.Globalization;
using System.IO;
using SharpLink.Server;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.UnitTests.Server;

public sealed partial class AdmissionControlTests
{
    [Test]
    public async Task Temporary1225MixedRateDebtIsRetainedWhileWaitingOnPartition()
    {
        var context = CreateContext();
        var options = new SharpLinkAdmissionControlOptions
        {
            MaxQueuedCalls = 1, MaxQueuedBytes = 128, MaxQueueDelay = TimeSpan.FromSeconds(10)
        };
        options.Global.UseConcurrency(2);
        options.Global.UseFixedWindow(rate =>
        {
            rate.PermitLimit = 2;
            rate.Window = TimeSpan.FromHours(1);
        });
        options.UsePartition(static c => c.ConnectionId, part =>
        {
            part.MaxPartitions = 1;
            part.UseConcurrency(1);
        });
        await using var controller = SharpLinkAdmissionController.Create(options, [], new ManualTimeProvider());
        var first = await controller.AcquireAsync(context, 1, false, CancellationToken.None);
        Ensure(first.IsAcquired, "one mixed three-slot holder must own the partition slot");
        var waiting = controller.AcquireAsync(context, 1, true, CancellationToken.None);
        Ensure(!waiting.IsCompleted && controller.QueuedCalls == 1 &&
            controller.GlobalConcurrencyStateForTests!.ActiveCount == 1,
            "second call spends one rate receipt but returns its first slot before the real partition wait");
        first.Lease!.Dispose();
        var second = await waiting;
        Ensure(second.IsAcquired && controller.GlobalConcurrencyStateForTests!.ActiveCount == 1,
            "supplied partition receipt must rejoin the old retained static rate receipt without spending it again");
        second.Lease!.Dispose();
        second.Lease.Dispose();
        var denied = await controller.AcquireAsync(context, 1, false, CancellationToken.None);
        Ensure(!denied.IsAcquired && denied.Reason == "rate", "two grants exhausted the exact fixed rate budget");
        Ensure(controller.QueuedCalls == 0 && controller.QueuedBytes == 0 && controller.ActivePermits == 0 &&
            controller.GlobalConcurrencyStateForTests!.ActiveCount == 0,
            "terminal failure must release pin, queue bytes and earlier permits without duplicate returns");
    }

    [Test]
    public async Task Temporary1225MeasureBorrowedAndControlAdmissionShapes()
    {
        const int count = 65_536;
        var output = new List<string>(6);
        var context = CreateContext();
        for (var n = 0; n < 5; n++)
        {
            var options = new SharpLinkAdmissionControlOptions();
            if (n != 0) options.Global.UseConcurrency(1);
            if (n is 3 or 4)
                options.AddContract(context.ContractId, static rule => rule.UseConcurrency(1));
            if (n != 4)
                options.UsePartition(static c => c.ConnectionId, rule =>
                {
                    rule.MaxPartitions = 1;
                    rule.UseConcurrency(1);
                    if (n == 2) rule.UseFixedWindow(rate =>
                    {
                        rate.PermitLimit = int.MaxValue;
                        rate.Window = TimeSpan.FromHours(1);
                    });
                });
            await using var controller = SharpLinkAdmissionController.Create(options, []);
            for (var i = 0; i < 16_384; i++) Temporary1225ImmediatelyConsume(controller, context);
            var values = new List<string>(3);
            for (var round = 0; round < 3; round++)
            {
                var before = GC.GetAllocatedBytesForCurrentThread();
                var start = Stopwatch.GetTimestamp();
                for (var i = 0; i < count; i++) Temporary1225ImmediatelyConsume(controller, context);
                var ns = Stopwatch.GetElapsedTime(start).TotalNanoseconds / count;
                var b = (GC.GetAllocatedBytesForCurrentThread() - before) / (double)count;
                values.Add(string.Create(CultureInfo.InvariantCulture, $"{b:F4},{ns:F2}"));
            }
            Ensure(controller.ActivePermits == 0 && controller.QueuedCalls == 0 &&
                controller.QueuedBytes == 0, "measured mixed/control shapes must drain fully");
            output.Add($"{n} {string.Join(' ', values)}");
            if (n == 3 && Environment.GetEnvironmentVariable("SHARPLINK_MIXED_LONG") == "1")
                output.Add("CPU " + Temporary1225MeasureUnchangedFlattenedPath(controller, context));
        }
        File.WriteAllLines(Environment.GetEnvironmentVariable("SHARPLINK_MIXED_RECEIPT")!, output);
    }

    private static string Temporary1225MeasureUnchangedFlattenedPath(
        SharpLinkAdmissionController controller, SharpLinkAdmissionContext context)
    {
        using var process = Process.GetCurrentProcess();
        var values = new List<string>(3);
        var window = TimeSpan.FromSeconds(1);
        for (var round = 0; round < 3; round++)
        {
            process.Refresh();
            var cpu = process.TotalProcessorTime;
            var start = Stopwatch.GetTimestamp();
            int operations = 0;
            do
            {
                for (var i = 0; i < 1024; i++) Temporary1225ImmediatelyConsume(controller, context);
                operations += 1024;
            } while (Stopwatch.GetElapsedTime(start) < window);
            var elapsed = Stopwatch.GetElapsedTime(start);
            process.Refresh();
            var used = process.TotalProcessorTime - cpu;
            values.Add(string.Create(CultureInfo.InvariantCulture,
                $"{operations},{used.TotalNanoseconds / operations:F2},{elapsed.TotalNanoseconds / operations:F2}"));
        }
        return string.Join(' ', values);
    }

    private static void Temporary1225ImmediatelyConsume(
        SharpLinkAdmissionController controller, SharpLinkAdmissionContext context)
    {
        var next = controller.AcquireAsync(context, 16, false, CancellationToken.None);
        if (!next.IsCompletedSuccessfully || !next.Result.IsAcquired)
            throw new InvalidOperationException("the measured shape must grant immediately");
        next.Result.Lease!.Dispose();
    }
}
