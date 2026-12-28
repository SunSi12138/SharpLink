using System.Linq;
using SharpLink.Client;
using static SharpLink.UnitTests.Client.SharpLinkClientLifecycleSharedSupport;
using static SharpLink.UnitTests.Client.SharpLinkClientLifecycleStartStopSupport;

namespace SharpLink.UnitTests.Client;

public sealed class SharpLinkClientInitialConcurrencyTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(5);

    [Test]
    public void InitialConcurrencyShouldValidateAndSnapshotIndependentlyOfPoolSize()
    {
        var options = new SharpLinkConnectionPoolOptions();
        Ensure(options.MaxConcurrentInitialConnections == 1, "initial connections default to serial");

        options.MaxConcurrentInitialConnections = 64;
        var snapshot = options.CloneValidated();
        options.MaxConcurrentInitialConnections = 1;
        Ensure(snapshot.MaxConcurrentInitialConnections == 64,
            "the snapshot must retain the bound even when the pool is smaller");

        foreach (var invalid in new[] { -1, 0, 65 })
        {
            options.MaxConcurrentInitialConnections = invalid;
            try
            {
                options.Validate();
                throw new Exception($"unexpectedly accepted initial concurrency {invalid}");
            }
            catch (ArgumentOutOfRangeException error)
            {
                Ensure(error.ParamName == nameof(options.MaxConcurrentInitialConnections),
                    "validation must identify the invalid concurrency setting");
            }
        }
    }

    [Test]
    public async Task DefaultShouldWaitForEachHandshakeBeforeDialingAgain()
    {
        var transport = new GatedTransport(2);
        await using var client = Build(transport, size: 2);

        var connect = client.ConnectAsync().AsTask();
        var first = await transport.StartHandshakeAsync(0);
        Ensure(transport.Count == 1, "the second dial must wait for the first handshake");
        await first.InjectSuccessfulHandshakeAsync();
        await transport.CompleteBatchAsync(1, 1);
        await connect.WaitAsync(Guard);
        Ensure(client.ReadyConnectionCount == 2, "serial initialization should fill the pool");
    }

    [Test]
    public async Task ConfiguredBoundShouldCoverDialsAndHandshakesUntilEachBatchSettles()
    {
        var transport = new GatedTransport(5);
        SharpLinkConnectionPoolOptions? draft = null;
        await using var client = ClientBuilderTestHelper.Build(transport, builder =>
            builder.UseConnectionPool(options =>
            {
                draft = options;
                options.MinConnections = options.MaxConnections = 5;
                options.MaxConcurrentInitialConnections = 2;
            }));
        draft!.MaxConcurrentInitialConnections = 1;

        var connect = client.ConnectAsync().AsTask();
        for (var start = 0; start < 4; start += 2)
        {
            // Both factory calls must enter before either transport is released.
            await transport.WaitForDialAsync(start + 1);
            Ensure(transport.Count == start + 2, "only one pair of dials may enter");
            var first = await transport.StartHandshakeAsync(start);
            var second = await transport.StartHandshakeAsync(start + 1);
            Ensure(transport.Count == start + 2, "unfinished handshakes still occupy both slots");

            await second.InjectSuccessfulHandshakeAsync();
            await WaitUntilAsync(() => client.ReadyConnectionCount == start + 1);
            Ensure(transport.Count == start + 2 && !connect.IsCompleted,
                "a single completed handshake cannot start another batch");
            await first.InjectSuccessfulHandshakeAsync();
        }

        var last = await transport.StartHandshakeAsync(4);
        Ensure(client.ReadyConnectionCount == 4 && client.ClusterState == SharpLinkClusterState.Connecting &&
               !connect.IsCompleted, "the final handshake must precede cluster readiness");
        await last.InjectSuccessfulHandshakeAsync();
        await connect.WaitAsync(Guard);
        Ensure(transport.Count == 5 && client.ReadyConnectionCount == 5 &&
               client.ClusterState == SharpLinkClusterState.Ready, "the final batch needs exactly one dial");
    }

    [Test]
    [Arguments(1)]
    [Arguments(3)]
    public async Task ResizeDuringInitialDialsShouldKeepTheFirstConnectionAndAvoidCompetingReconnects(int target)
    {
        var transport = new GatedTransport(3);
        var jitter = new FixedReconnectJitter(TimeSpan.FromSeconds(30));
        await using var client = ClientBuilderTestHelper.Build(transport, builder => builder
            .UseReconnectJitterForTesting(jitter)
            .UseConnectionPool(options =>
            {
                options.MinConnections = options.MaxConnections = 2;
                options.MaxConcurrentInitialConnections = 2;
            }));

        var connect = client.ConnectAsync().AsTask();
        await Task.WhenAll(transport.WaitForDialAsync(0), transport.WaitForDialAsync(1));
        ((ISharpLinkClient)client).UpdateFixedConnectionPoolSizing(target, target).RequirePublished();

        var first = await transport.StartHandshakeAsync(0);
        await first.InjectSuccessfulHandshakeAsync();
        await WaitUntilAsync(() => client.ReadyConnectionCount == 1);
        var retained = GetOnlyReadyConnection(client);
        var second = await transport.StartHandshakeAsync(1);
        Ensure(!connect.IsCompleted && transport.Count == 2,
            "resizing must let both initial dials settle before any further work");
        await second.InjectSuccessfulHandshakeAsync();

        if (target == 3)
        {
            var third = await transport.StartHandshakeAsync(2);
            Ensure(client.ReadyConnectionCount == 2 && !connect.IsCompleted,
                "growth must add exactly one dial after the initial pair settles");
            await third.InjectSuccessfulHandshakeAsync();
        }

        await connect.WaitAsync(Guard);
        Ensure(client.ClusterState == SharpLinkClusterState.Ready && client.ReadyConnectionCount == target,
            "the original connect should satisfy the updated pool size");
        Ensure(retained.CanAcceptCalls && !first.OutputCompletion.IsCompleted,
            "resizing cannot roll back the first successful handshake");
        if (target == 1)
            Ensure(ReferenceEquals(retained, GetOnlyReadyConnection(client)) && second.OutputCompletion.IsCompleted,
                "shrink must dispose only the surplus transport before connect returns");

        await client.StopAsync().AsTask().WaitAsync(Guard);
        Ensure(transport.Count == Math.Max(2, target) &&
               jitter.ScaleTwentyPercentCalls == 0 && jitter.AddQuarterWindowCalls == 0,
            "initialization should meet the new minimum without scheduling a competing reconnect");
    }

    [Test]
    public async Task CancellingOneWaiterShouldLeaveTheSharedBatchRunning()
    {
        var transport = new GatedTransport(2);
        await using var client = Build(transport, size: 2, concurrency: 2);
        using var cancellation = new CancellationTokenSource();
        var cancelled = client.ConnectAsync(cancellation.Token).AsTask();
        await transport.WaitForDialAsync(1);
        var survivor = client.ConnectAsync().AsTask();
        cancellation.Cancel();

        await EnsureCancelledAsync(cancelled.WaitAsync(Guard));
        Ensure(!survivor.IsCompleted, "the other caller should still be waiting");
        await transport.CompleteBatchAsync(0, 2);
        await survivor.WaitAsync(Guard);
        Ensure(transport.Count == 2 && client.ReadyConnectionCount == 2,
            "both original dials must survive caller cancellation");
    }

    [Test]
    public async Task StopShouldDrainAnUnfinishedBatchAndPreventLaterDials()
    {
        var transport = new GatedTransport(5);
        await using var client = Build(transport, size: 5, concurrency: 2);
        var connect = client.ConnectAsync().AsTask();
        var ready = await transport.CompleteBatchAsync(0, 2);
        await transport.WaitForDialAsync(3);
        var handshaking = await transport.StartHandshakeAsync(2);

        await client.StopAsync().AsTask().WaitAsync(Guard);
        Ensure(connect.IsCompleted, "stop must drain the shared initialization task");
        var failure = await CaptureSharpLinkExceptionAsync(connect);
        Ensure(failure.Code == SharpLinkErrorCode.ConnectionClosed,
            "shutdown should interrupt the lower-index handshake");
        Ensure(transport.Count == 4 && client.ReadyConnectionCount == 0 &&
               client.ClusterState == SharpLinkClusterState.Stopped,
            "shutdown cannot start the last batch or retain ready connections");
        Ensure(handshaking.OutputCompletion.IsCompleted && ready.All(c => c.OutputCompletion.IsCompleted),
            "shutdown must release both the pending handshake and previously ready transports");
    }

    [Test]
    public async Task StopInsideTheFactoryShouldPreventLaunchingItsRemainingSiblings()
    {
        var transport = new StoppingTransport();
        await using var client = ClientBuilderTestHelper.Build(transport, builder =>
            builder.UseConnectionPool(options =>
            {
                options.MinConnections = options.MaxConnections = 4;
                options.MaxConcurrentInitialConnections = 4;
            }));
        Task? stopping = null;
        transport.RequestStop = () => stopping = client.StopAsync().AsTask();
        var error = await CaptureSharpLinkExceptionAsync(client.ConnectAsync().AsTask().WaitAsync(Guard));
        Ensure(error.Code == SharpLinkErrorCode.ConnectionClosed, "shutdown must fail the pending connect");
        await stopping!.WaitAsync(Guard);
        Ensure(transport.Count == 1 && client.ClusterState == SharpLinkClusterState.Stopped,
            "no new factory call may start after a synchronous stop in the first dial");
    }

    [Test]
    public async Task ReverseFailuresShouldSelectLowestIndexRollBackEverySuccessAndAllowRetry()
    {
        var transport = new GatedTransport(13);
        await using var client = Build(transport, size: 7, concurrency: 3);
        var connect = client.ConnectAsync().AsTask();
        var ready = await transport.CompleteBatchAsync(0, 3);

        // Fail index 5 first, then let index 4 succeed while index 3 is still dialing.
        var rejected = await transport.StartHandshakeAsync(5);
        using var payload = new PooledByteBufferWriter();
        ProtocolV2PayloadCodec.WriteError(payload, SharpLinkErrorCode.Unavailable, "later dial", 128, out _);
        await rejected.InjectFrameAsync(ProtocolV2FrameType.HandshakeResponse, ProtocolV2FrameFlags.Error,
            0, payload.WrittenMemory);
        await WaitUntilAsync(() => rejected.OutputCompletion.IsCompleted);
        var sibling = await transport.StartHandshakeAsync(4);
        await sibling.InjectSuccessfulHandshakeAsync();
        await WaitUntilAsync(() => client.ReadyConnectionCount == 4);
        Ensure(!connect.IsCompleted && transport.Count == 6,
            "rollback must await the entire failed batch without starting the next one");

        var primary = new SharpLinkException(SharpLinkErrorCode.ConnectionClosed, "earlier dial");
        transport.Fail(3, primary);
        var failure = await CaptureSharpLinkExceptionAsync(connect.WaitAsync(Guard));
        Ensure(ReferenceEquals(primary, failure), "failure order must follow dial index");
        Ensure(transport.Count == 6 && client.ReadyConnectionCount == 0 &&
               client.ClusterState == SharpLinkClusterState.Unavailable,
            "the failed attempt must leave no published connections or subsequent dials");
        Ensure(sibling.OutputCompletion.IsCompleted && ready.All(c => c.OutputCompletion.IsCompleted),
            "rollback must dispose successes from the previous and failed batches");

        var retry = client.ConnectAsync().AsTask();
        await transport.CompleteBatchAsync(6, 3);
        await transport.CompleteBatchAsync(9, 3);
        await transport.CompleteBatchAsync(12, 1);
        await retry.WaitAsync(Guard);
        Ensure(client.ReadyConnectionCount == 7 && client.ClusterState == SharpLinkClusterState.Ready,
            "retry must fill the pool with fresh connections");
    }

    private static SharpLinkClient Build(GatedTransport transport, int size, int? concurrency = null)
        => ClientBuilderTestHelper.Build(transport, builder => builder.UseConnectionPool(options =>
        {
            options.MinConnections = options.MaxConnections = size;
            if (concurrency.HasValue)
                options.MaxConcurrentInitialConnections = concurrency.Value;
        }));

    private sealed class StoppingTransport : IClientTransportFactory
    {
        internal Action? RequestStop;
        internal int Count;

        public ValueTask<ITransportConnection> ConnectAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Count);
            RequestStop!();
            return ValueTask.FromException<ITransportConnection>(
                new SharpLinkException(SharpLinkErrorCode.ConnectionClosed, "stopping"));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    internal sealed class GatedTransport(int attempts) : IClientTransportFactory
    {
        private readonly Dial[] _dials = Enumerable.Range(0, attempts).Select(_ => new Dial()).ToArray();
        private int _count;

        internal int Count => Volatile.Read(ref _count);

        public ValueTask<ITransportConnection> ConnectAsync(CancellationToken cancellationToken = default)
        {
            var dial = _dials[Interlocked.Increment(ref _count) - 1];
            var result = dial.Result.Task.WaitAsync(cancellationToken);
            dial.Started.SetResult();
            return new(result);
        }

        internal Task WaitForDialAsync(int index) => _dials[index].Started.Task.WaitAsync(Guard);

        internal void Fail(int index, Exception error) => _dials[index].Result.SetException(error);

        internal async Task<TestTransportConnection> StartHandshakeAsync(int index)
        {
            await WaitForDialAsync(index);
            var connection = new TestTransportConnection();
            _dials[index].Result.SetResult(connection);
            await connection.WaitForSentPacket(ProtocolV2FrameType.HandshakeRequest).WaitAsync(Guard);
            return connection;
        }

        internal async Task<TestTransportConnection[]> CompleteBatchAsync(int start, int count)
        {
            var batch = new TestTransportConnection[count];
            for (var index = 0; index < count; index++)
                batch[index] = await StartHandshakeAsync(start + index);
            foreach (var connection in batch)
                await connection.InjectSuccessfulHandshakeAsync();
            return batch;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private sealed class Dial
        {
            internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal readonly TaskCompletionSource<ITransportConnection> Result =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }
}
