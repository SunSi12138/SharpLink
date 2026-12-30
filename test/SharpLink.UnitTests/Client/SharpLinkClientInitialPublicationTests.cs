using System.Reflection;
using SharpLink.Client;
using SharpLink.UnitTests.Runtime;
using static SharpLink.UnitTests.Client.SharpLinkClientLifecycleSharedSupport;
using GatedTransport = SharpLink.UnitTests.Client.SharpLinkClientInitialConcurrencyTests.GatedTransport;

namespace SharpLink.UnitTests.Client;

public sealed class SharpLinkClientInitialPublicationTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(5);

    [Test]
    public async Task BufferedProtocolFailureShouldRunOutsideThePoolGate()
    {
        var transport = new GatedTransport(2);
        var publish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var client = Build(transport, ct => new ValueTask(publish.Task.WaitAsync(ct)));
        var gate = (Lock)typeof(SharpLinkClient).GetField(
            "_poolGate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(client)!;
        var failureHeldGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var connect = client.ConnectAsync().AsTask();
        await transport.WaitForDialAsync(1);
        var peer = await transport.StartHandshakeAsync(0);
        client._beforeFatalFailurePublicationTestHook = connection =>
        {
            if (connection.Session.Id == peer.Id)
                failureHeldGate.TrySetResult(gate.IsHeldByCurrentThread);
        };
        try
        {
            // The manifest ends the handshake. Buffer another response before the first
            // normal read so the failure path can run synchronously at loop startup.
            await peer.InjectSuccessfulHandshakeAsync();
            await peer.InjectSuccessfulHandshakeAsync();
            publish.SetResult();
            Ensure(!await failureHeldGate.Task.WaitAsync(Guard),
                "a buffered protocol failure must release the pool gate before requesting recovery");

            await transport.CompleteBatchAsync(1, 1);
            await connect.WaitAsync(Guard);
            await client.StopAsync().AsTask().WaitAsync(Guard);
            Ensure(client.FrameworkTaskSnapshotForDiagnostics.IsDrained && peer.OutputCompletion.IsCompleted,
                "stop must drain the initial loops and the failed connection's cleanup");
        }
        finally
        {
            client._beforeFatalFailurePublicationTestHook = null;
        }
    }

    [Test]
    public async Task RefreshShouldDropItsSourceWhenTheSharedInitialBatchRollsBack()
    {
        await VerifyRefreshDuringInitialDialsAsync(concurrency: 2, failSecond: true);
        await VerifyRefreshDuringInitialDialsAsync(concurrency: 1, failSecond: true);
        await VerifyRefreshDuringInitialDialsAsync(concurrency: 1, failSecond: false);
    }

    private static async Task VerifyRefreshDuringInitialDialsAsync(int concurrency, bool failSecond)
    {
        var transport = new GatedTransport(4);
        await using var client = Build(transport, concurrency: concurrency);
        var waiting = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client._beforeInitialRefreshWaitTestHook = initial => waiting.TrySetResult(initial);
        client._beforeSessionRefreshWorkerReleaseTestHook = () => released.TrySetResult();
        try
        {
            var connect = client.ConnectAsync().AsTask();
            var peer = await transport.StartHandshakeAsync(0);
            await peer.InjectSuccessfulHandshakeAsync(ProtocolV2Capabilities.SessionRefresh);
            await transport.WaitForDialAsync(1);
            await peer.WaitForSentPacket(ProtocolV2FrameType.Ping).WaitAsync(Guard);
            var source = GetOnlyReadyConnection(client);
            using var payload = new PooledByteBufferWriter();
            ProtocolV2PayloadCodec.WriteSessionRefreshRequested(payload, new(Guid.NewGuid(), 1));
            await peer.InjectFrameAsync(ProtocolV2FrameType.SessionRefreshRequested,
                ProtocolV2FrameFlags.None, 0, payload.WrittenMemory);

            // An unguarded refresh can dial and commit the replacement while
            // the second factory call is blocked. Join that cut before failing it.
            var third = transport.WaitForDialAsync(2);
            if (await Task.WhenAny(waiting.Task, third) == third)
            {
                await third;
                Ensure(failSecond, "refresh advanced before the second dial finished");
                await transport.CompleteBatchAsync(2, 1);
                await released.Task.WaitAsync(Guard);
            }
            else
            {
                Ensure(ReferenceEquals(await waiting.Task, connect) && !connect.IsCompleted && transport.Count == 2,
                    "refresh must wait for the same unfinished initial batch that published the source");
            }

            if (!failSecond)
            {
                await transport.CompleteBatchAsync(1, 1);
                await connect.WaitAsync(Guard);
                await third;
                await transport.CompleteBatchAsync(2, 1);
                await released.Task.WaitAsync(Guard);
                await WaitUntilAsync(() => peer.OutputCompletion.IsCompleted);
                Ensure(transport.Count == 3 && client.ReadyConnectionCount == 2 &&
                       source.SessionRefreshRedirect is not null,
                    "a successful initial pool must apply its buffered refresh exactly once");
                return;
            }

            var primary = new SharpLinkException(SharpLinkErrorCode.ConnectionClosed, "second dial failed");
            transport.Fail(1, primary);
            var failure = await CaptureSharpLinkExceptionAsync(connect.WaitAsync(Guard));
            await released.Task.WaitAsync(Guard);
            Ensure(ReferenceEquals(failure, primary) && peer.OutputCompletion.IsCompleted &&
                   source.State == ClientConnectionState.Closed && source.SessionRefreshRedirect is null,
                "rollback must close the original session and preserve the sibling dial's failure");
            Ensure(transport.Count == 2 && client.ReadyConnectionCount == 0 &&
                   client.ClusterState == SharpLinkClusterState.Unavailable,
                "the refresh worker must discard the retired source without dialing a replacement");

            var retry = client.ConnectAsync().AsTask();
            await third;
            await transport.CompleteBatchAsync(2, 1);
            await transport.CompleteBatchAsync(3, 1);
            await retry.WaitAsync(Guard);
            Ensure(transport.Count == 4 && client.ReadyConnectionCount == 2 &&
                   client.ClusterState == SharpLinkClusterState.Ready,
                "retry after rollback must acquire two fresh connections");
        }
        finally
        {
            client._beforeInitialRefreshWaitTestHook = null;
            client._beforeSessionRefreshWorkerReleaseTestHook = null;
        }
    }

    private static SharpLinkClient Build(GatedTransport transport,
        Func<CancellationToken, ValueTask>? beforeReady = null, int concurrency = 2)
        => ClientBuilderTestHelper.Build(transport, builder =>
        {
            builder.UseTimeProvider(new ManualTimeProvider());
            if (beforeReady is not null)
                builder.UseBeforeReadyPublicationTestHook(beforeReady);
            builder.UseConnectionPool(pool =>
            {
                pool.MinConnections = pool.MaxConnections = 2;
                pool.MaxConcurrentInitialConnections = concurrency;
            });
        });
}
