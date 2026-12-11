using System.Diagnostics;
using System.Threading.Tasks.Sources;
using SharpLink.Client;
using SharpLink.UnitTests.Runtime;
using static SharpLink.UnitTests.Client.SharpLinkClientRetryBehaviorSupport;
using static SharpLink.UnitTests.Client.SharpLinkClientRetrySharedSupport;

namespace SharpLink.UnitTests.Client;

[NotInParallel]
public sealed class Temporary1179OwnershipTests
{
    [Test]
    public async Task ReadyReceiptConsumedBeforePublicConsumption() => await DriveHandoffAsync(true);

    [Test]
    public async Task PendingReceiptConsumedBeforePublicConsumption() => await DriveHandoffAsync(false);

    private static async Task DriveHandoffAsync(bool ready)
    {
        await using var client = ClientBuilderTestHelper.Build(new TestClientTransportFactory());
        for (var terminal = 0; terminal < 3; terminal++)
        {
            using var activity = new Activity("held-observer");
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            Exception? error = terminal switch
            {
                1 => new InvalidOperationException("authoritative"),
                2 => new OperationCanceledException(cancellation.Token),
                _ => null,
            };
            var source = new HeldReceipt(activity);
            if (ready) source.Complete(error);
            var publicResult = client.Temporary1179Handoff(source.Receipt);
            if (!ready)
            {
                Check(!publicResult.IsCompleted && source.Reads == 0 && source.Held &&
                    client.Temporary1179LogicalCount == 1, "pending source was not owned by the private awaiter");
                source.Complete(error);
            }
            var timeout = Stopwatch.StartNew();
            while (!publicResult.IsCompleted && timeout.Elapsed < TimeSpan.FromSeconds(5))
                await Task.Delay(1);
            Check(publicResult.IsCompleted && source.Reads == 1 && !source.Held &&
                client.Temporary1179LogicalCount == 0, "private observer was retained across public handoff");
            int actual = -1;
            Exception? observed = null;
            try { actual = await publicResult; }
            catch (Exception found) { observed = found; }
            Check((error is OperationCanceledException ?
                observed is OperationCanceledException canceled && canceled.CancellationToken == cancellation.Token :
                ReferenceEquals(observed, error)) && (error is not null || actual == 42),
                "authoritative terminal result changed");
            Check(source.Reads == 1 && client.Temporary1179LogicalCount == 0, "result consumed or count released twice");
        }
    }

    [Test]
    public async Task PreparedDirectRetrySelectsOnlyFullSampleAndClosesActivityBeforeHandoff()
    {
        var transport = new TestClientTransportFactory();
        await using var preparedClient = CreateRetryClient(transport, policy: null, maxAttempts: 2);
        await preparedClient.ConnectAsync();
        var prepared = await ClientInvokerTestHelper.PrepareAsync(preparedClient, transport);
        var activitySource = SharpLinkTelemetry.ClientActivitySource;
        var sample = (int)ActivitySamplingResult.AllDataAndRecorded;
        var starts = 0;
        var stops = 0;
        var logicalActualMask = 0;
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => ReferenceEquals(source, activitySource),
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => (ActivitySamplingResult)Volatile.Read(ref sample),
            SampleUsingParentId = (ref ActivityCreationOptions<string> _) => (ActivitySamplingResult)Volatile.Read(ref sample),
            ActivityStarted = activity =>
            {
                if (activity.OperationName != "sharplink.rpc") return;
                var before = activity.IsAllDataRequested;
                var requested = (ActivitySamplingResult)Volatile.Read(ref sample);
                // This test controls the actual logical Activity bit. The runner may
                // compose arbitrary external listeners with our requested sample result.
                if (requested == ActivitySamplingResult.PropagationData)
                    activity.IsAllDataRequested = false;
                Volatile.Write(ref logicalActualMask, (before ? 1 : 0) | (activity.IsAllDataRequested ? 2 : 0));
                Interlocked.Increment(ref starts);
            },
            ActivityStopped = activity =>
            {
                if (activity.OperationName == "sharplink.rpc") Interlocked.Increment(ref stops);
            },
        };
        ActivitySource.AddActivityListener(listener);
        var predecessor = Activity.Current;
        for (var iteration = 0; iteration < 2; iteration++)
        {
            var invocation = ClientInvokerTestHelper.InvokeIdempotentUnaryAsync(preparedClient, prepared: prepared);
            var first = await WaitForProbeRequestAsync(transport);
            Check(!invocation.IsCompleted && ReferenceEquals(predecessor, Activity.Current), "launch mutated caller context or was not truly pending");
            Check(Volatile.Read(ref preparedClient.Temporary1179SampledLaunches) == 1,
                $"iteration={iteration} hits={preparedClient.Temporary1179SampledLaunches} requested={(ActivitySamplingResult)sample}, actualBefore={(logicalActualMask & 1) != 0}, actualAfter={(logicalActualMask & 2) != 0}");
            await InjectErrorAsync(transport, first, SharpLinkErrorCode.Unavailable);
            var second = await WaitForProbeRequestAsync(transport);
            await transport.Connection.InjectInt32ResponseAsync(unchecked((long)second.RequestId));
            var timeout = Stopwatch.StartNew();
            while (!invocation.IsCompleted && timeout.Elapsed < TimeSpan.FromSeconds(5)) await Task.Delay(1);
            Check(invocation.IsCompleted && Volatile.Read(ref starts) == iteration + 1 &&
                Volatile.Read(ref stops) == iteration + 1 && preparedClient.Temporary1179LogicalCount == 0,
                $"iteration={iteration} completed={invocation.IsCompleted} logical starts={starts} stops={stops} owner={preparedClient.Temporary1179LogicalCount}");
            Console.WriteLine($"PROBE1179 full={iteration == 0} hits={preparedClient.Temporary1179SampledLaunches} actualBefore={(logicalActualMask & 1) != 0} actualAfter={(logicalActualMask & 2) != 0} starts={starts} stops={stops} owners={preparedClient.Temporary1179LogicalCount}");
            _ = await invocation;
            Volatile.Write(ref sample, (int)ActivitySamplingResult.PropagationData);
        }
    }

    private static async Task<ProtocolV2FrameHeader> WaitForProbeRequestAsync(TestClientTransportFactory transport)
    {
        var frame = await transport.Connection.WaitForSentFrame(ProtocolV2FrameType.Request)
            .WaitAsync(TimeSpan.FromSeconds(5));
        return frame.Header;
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class HeldReceipt(Activity? held) : IValueTaskSource<int>
    {
        private ManualResetValueTaskSourceCore<int> _core = new() { RunContinuationsAsynchronously = true };
        private Activity? _held = held;
        private int _reads;
        internal int Reads => Volatile.Read(ref _reads);
        internal bool Held => Volatile.Read(ref _held) is not null;
        internal ValueTask<int> Receipt => new(this, _core.Version);
        internal void Complete(Exception? error)
        {
            if (error is null) _core.SetResult(42);
            else _core.SetException(error);
        }
        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);
        public int GetResult(short token)
        {
            Interlocked.Increment(ref _reads);
            Interlocked.Exchange(ref _held, null);
            return _core.GetResult(token);
        }
        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => _core.OnCompleted(continuation, state, token, flags);
    }
}
