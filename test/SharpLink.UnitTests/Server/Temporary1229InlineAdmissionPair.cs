using System.IO;
using System.Reflection;
using System.Threading.RateLimiting;
using SharpLink.Server;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.UnitTests.Server;

public sealed partial class AdmissionControlTests
{
    [Test]
    public async Task Temporary1229TwoMatchedSlotsKeepEveryPermitOrderedAndDrain()
    {
        await using var kernel = new AdmissionStateKernel(TimeProvider.System);
        var order = new List<int>();
        var first = new Temporary1229ScriptedLimiter(new Temporary1229Lease(true, 1, order));
        var other = new Temporary1229ScriptedLimiter(new Temporary1229Lease(true, 2, order));
        using (var direct = Temporary1229Request(first, other))
        {
            Ensure(direct.TryAcquire(kernel, out var receipt, out _), "both actual matched slots accepted");
            receipt!.Dispose();
            receipt.Dispose();
            Ensure(order.Count == 2 && order[0] == 2 && order[1] == 1,
                "release each physical permit once, downstream before upstream");
        }

        order.Clear();
        first = new Temporary1229ScriptedLimiter(new Temporary1229Lease(true, 1, order));
        other = new Temporary1229ScriptedLimiter(new Temporary1229Lease(false, -2, order));
        using (var rejected = Temporary1229Request(first, other))
        {
            Ensure(!rejected.TryAcquire(kernel, out var noReceipt, out var failed) &&
                noReceipt is null && ReferenceEquals(failed.Limiter, other),
                "the second slot rejects after a real acquired first physical grant");
            Ensure(order.Count == 2 && order[0] == -2 && order[1] == 1,
                "dispose the failed downstream grant then return the first physical permit exactly once");
        }

        var ctx = CreateContext();
        var options = new SharpLinkAdmissionControlOptions
        {
            MaxQueuedCalls = 1, MaxQueuedBytes = 128, MaxQueueDelay = TimeSpan.FromSeconds(2)
        };
        options.Global.UseConcurrency(2);
        options.AddContract(ctx.ContractId, static rule => rule.UseConcurrency(1));
        await using var controller = SharpLinkAdmissionController.Create(options, [], new ManualTimeProvider());
        var holder = await controller.AcquireAsync(ctx, 16, allowQueue: false, CancellationToken.None);
        Ensure(holder.IsAcquired, "initial real two-slot holder");
        var waiting = controller.AcquireAsync(ctx, 24, allowQueue: true, CancellationToken.None);
        Ensure(!waiting.IsCompleted && controller.QueuedCalls == 1 && controller.QueuedBytes == 24 &&
            controller.GlobalConcurrencyStateForTests!.ActiveCount == 1 && controller.ActivePermits == 1,
            "first real permit has returned before waiting on the second slot");
        holder.Lease!.Dispose();
        var granted = await waiting;
        Ensure(granted.IsAcquired && controller.GlobalConcurrencyStateForTests!.ActiveCount == 1 &&
            controller.QueuedCalls == 0 && controller.QueuedBytes == 0 && controller.ActivePermits == 1,
            "the real supplied second grant and its new first grant are physically held by one receipt");
        granted.Lease!.Dispose();
        granted.Lease.Dispose();
        Ensure(controller.GlobalConcurrencyStateForTests!.ActiveCount == 0 && controller.ActivePermits == 0,
            "both actual grants and the logical permit returned exactly once");
    }

    [Test]
    public async Task Temporary1229MeasuresOnlyImmediateGrantStorage()
    {
        const int count = 65_536;
        var candidate = Environment.GetEnvironmentVariable("SHARPLINK_INLINE_PAIR") == "1";
        var sizes = new long[3];
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var resource = typeof(AdmissionLease).GetField("_singleResource", flags)!;
        var additional = typeof(AdmissionLease).GetField(candidate ? "_additionalLeases" : "_leases", flags)!;
        var context = CreateContext();
        for (var n = 1; n <= 3; n++)
        {
            var options = new SharpLinkAdmissionControlOptions();
            options.Global.UseConcurrency(1);
            if (n >= 2) options.AddContract(context.ContractId, static rule => rule.UseConcurrency(1));
            if (n >= 3) options.AddMethod(context.ContractId, context.MethodId, static rule => rule.UseConcurrency(1));
            await using var controller = SharpLinkAdmissionController.Create(options, []);
            var one = await controller.AcquireAsync(context, 16, false, CancellationToken.None);
            var secondOrArray = additional.GetValue(one.Lease);
            Ensure(n == 1 ? resource.GetValue(one.Lease) is ResizableConcurrencyState && secondOrArray is null :
                n == 2 && candidate ? secondOrArray is RateLimitLease :
                secondOrArray is RateLimitLease?[] slots && slots.Length == n,
                "the exact receipt representation must match the selected stock/inline and control path");
            one.Lease!.Dispose();
            for (var i = 0; i < 8192; i++) Temporary1229ImmediatelyConsume(controller, context);
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < count; i++) Temporary1229ImmediatelyConsume(controller, context);
            sizes[n - 1] = GC.GetAllocatedBytesForCurrentThread() - before;
            Ensure(controller.ActivePermits == 0 && controller.QueuedCalls == 0 && controller.QueuedBytes == 0,
                "single, pair and three-slot controls all fully drained");
        }
        File.WriteAllText(Environment.GetEnvironmentVariable("SHARPLINK_PAIR_RECEIPT")!,
            $"PAIR_RECEIPT count={count} one={sizes[0]} two={sizes[1]} three={sizes[2]}");
    }

    private static void Temporary1229ImmediatelyConsume(
        SharpLinkAdmissionController controller, SharpLinkAdmissionContext context)
    {
        var next = controller.AcquireAsync(context, 16, false, CancellationToken.None);
        if (!next.IsCompletedSuccessfully)
            throw new InvalidOperationException("the measured control must complete inline");
        var decision = next.Result;
        if (!decision.IsAcquired)
            throw new InvalidOperationException("the measured control must always grant");
        decision.Lease!.Dispose();
    }

    private static AdmissionRequest Temporary1229Request(RateLimiter first, RateLimiter second)
        => new([new(first, "global", "concurrency", false), new(second, "contract", "concurrency", false)],
            2, partition: null);

    private sealed class Temporary1229ScriptedLimiter(Temporary1229Lease result) : RateLimiter
    {
        public override TimeSpan? IdleDuration => null;
        public override RateLimiterStatistics? GetStatistics() => null;
        protected override RateLimitLease AttemptAcquireCore(int permitCount) => result;
        protected override ValueTask<RateLimitLease> AcquireAsyncCore(int permitCount, CancellationToken cancellationToken)
            => ValueTask.FromResult<RateLimitLease>(result);
    }

    private sealed class Temporary1229Lease(bool acquired, int ordinal, List<int> order) : RateLimitLease
    {
        public override bool IsAcquired => acquired;
        public override IEnumerable<string> MetadataNames => [];
        public override bool TryGetMetadata(string metadataName, out object? metadata)
        {
            metadata = null;
            return false;
        }
        protected override void Dispose(bool disposing) => order.Add(ordinal);
    }
}