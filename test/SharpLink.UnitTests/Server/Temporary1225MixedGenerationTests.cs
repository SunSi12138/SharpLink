using System.Net;
using System.Threading;
using SharpLink.Server;

namespace SharpLink.UnitTests.Server;

public sealed class Temporary1225MixedGenerationTests
{
    private static readonly Func<SharpLinkAdmissionContext, string?> ConnectionSelector =
        static context => context.ConnectionId;
    private static readonly Func<SharpLinkAdmissionContext, string?> ReplacementSelector =
        static context => $"replacement:{context.ConnectionId}";

    [Test]
    public async Task SelectorReplacementShouldKeepOldQueuedRequestOnOldNamespace()
    {
        await using var server = CreateServer();
        var publicServer = (ISharpLinkServer)server;
        publicServer.EnableAdmissionControl(options =>
        {
            ConfigureQueue(options);
            options.Global.UseConcurrency(4);
            ConfigurePartitionConcurrency(options, ConnectionSelector, maxPartitions: 8, permitLimit: 1);
        });
        var source = Current(server);
        Ensure(source.TryAcquireUse(), "test must retain the old captured program generation");
        var oldPool = source.Controller.PartitionStateForTests!;
        var context = Context("tenant-a");

        var holder = await source.Controller.AcquireAsync(context, 1, true, CancellationToken.None);
        var queued = source.Controller.AcquireAsync(context, 1, true, CancellationToken.None).AsTask();
        await WaitUntilAsync(() => source.Kernel.QueuedCalls == 1,
            "old request must be queued before selector replacement");

        publicServer.UpdateAdmissionControl(options =>
        {
            ConfigureQueue(options);
            options.Global.UseConcurrency(4);
            ConfigurePartitionConcurrency(options, ReplacementSelector, maxPartitions: 8, permitLimit: 1);
        });
        var replacement = Current(server);
        var newPool = replacement.Controller.PartitionStateForTests!;
        Ensure(!ReferenceEquals(oldPool, newPool),
            "selector replacement must publish a distinct namespace generation");

        var newRequest = await replacement.Controller.AcquireAsync(context, 1, false, CancellationToken.None);
        Ensure(newRequest.IsAcquired,
            "new selector generation must have an independent empty entry dictionary and limiter state");
        Ensure(!queued.IsCompleted,
            "old queued request must remain attached to the captured old namespace");

        holder.Lease!.Dispose();
        var oldAdmitted = await queued;
        Ensure(oldAdmitted.IsAcquired,
            "old queued request must complete normally after the old holder releases");
        oldAdmitted.Lease!.Dispose();
        newRequest.Lease!.Dispose();
        source.ReleaseUse();
    }

    private static SharpLinkServer CreateServer()
    {
        var builder = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback);
        return (SharpLinkServer)builder.Build();
    }

    private static AdmissionProgram Current(SharpLinkServer server)
        => server.CurrentAdmissionProgramForTests ??
            throw new Exception("assert failed: expected enabled admission publication");

    private static SharpLinkAdmissionContext Context(string connectionId)
        => new(101, 202, RpcMethodKind.Unary, connectionId, null, null);

    private static void ConfigurePartitionConcurrency(
        SharpLinkAdmissionControlOptions options,
        Func<SharpLinkAdmissionContext, string?> selector,
        int maxPartitions,
        int permitLimit)
    {
        options.UsePartition(selector, partition =>
        {
            partition.MaxPartitions = maxPartitions;
            partition.IdleTimeout = TimeSpan.FromHours(1);
            partition.UseConcurrency(permitLimit);
        });
    }

    private static void ConfigurePartitionTokenBucket(
        SharpLinkAdmissionControlOptions options,
        Func<SharpLinkAdmissionContext, string?> selector,
        int tokenLimit,
        int tokensPerPeriod)
    {
        options.UsePartition(selector, partition =>
        {
            partition.MaxPartitions = 8;
            partition.IdleTimeout = TimeSpan.FromHours(1);
            partition.UseTokenBucket(rate =>
            {
                rate.TokenLimit = tokenLimit;
                rate.TokensPerPeriod = tokensPerPeriod;
                rate.ReplenishmentPeriod = TimeSpan.FromHours(1);
            });
        });
    }

    private static SharpLinkAdmissionControlOptions PartitionOptions(
        Func<SharpLinkAdmissionContext, string?> selector,
        int maxPartitions,
        TimeSpan idleTimeout)
    {
        var options = new SharpLinkAdmissionControlOptions();
        options.UsePartition(selector, partition =>
        {
            partition.MaxPartitions = maxPartitions;
            partition.IdleTimeout = idleTimeout;
            partition.UseConcurrency(1);
        });
        return options;
    }

    private static void ConfigureQueue(SharpLinkAdmissionControlOptions options)
    {
        options.MaxQueuedCalls = 8;
        options.MaxQueuedBytes = 4096;
        options.MaxQueueDelay = TimeSpan.FromMinutes(1);
    }

    private static Exception? CaptureFailure(Action action)
    {
        try
        {
            action();
            return null;
        }
        catch (Exception exception)
        {
            return exception;
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string scenario)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            while (!condition())
                await Task.Delay(10, timeout.Token);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            throw new Exception($"assert failed: {scenario}");
        }
    }

    private static void Ensure(bool condition, string scenario)
    {
        if (!condition)
            throw new Exception($"assert failed: {scenario}");
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private long _timestamp;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Volatile.Read(ref _timestamp);

        public override DateTimeOffset GetUtcNow()
            => DateTimeOffset.UnixEpoch + TimeSpan.FromTicks(GetTimestamp());

        internal void Advance(TimeSpan elapsed)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(elapsed, TimeSpan.Zero);
            Interlocked.Add(ref _timestamp, elapsed.Ticks);
        }
    }
}
