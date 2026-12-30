using System.Buffers.Binary;
using System.Linq;
using System.Threading.Channels;
using SharpLink.Client;
using SharpLink.Sdk;

namespace SharpLink.UnitTests.Client;

public sealed class SharpLinkClientRemoteContractReadinessTests : SharpLinkMultiClusterClientTestBase
{
    private const long OrdersContractId = 8_101;
    private const long ObservationContractId = 8_102;
    private static readonly RpcHash128 MatchingHash = Manifest.Instance.RpcAssemblyHash;
    private static readonly RpcHash128 WrongHash = new(1, 2);

    [Test]
    public async Task WaitShouldEstablishInitialConnectivityAndObserveMatchingHandshake()
    {
        var transport = new TestClientTransportFactory();
        await using var client = CreateBuilder().UseTransport(transport).Build();

        await client.WaitForRemoteContractAsync(OrdersContractId, MatchingHash)
            .AsTask().WaitAsync(RaceCoordinationTimeout);

        Ensure(client.ClusterState == SharpLinkClusterState.Ready && transport.ConnectCount == 1,
            "remote contract readiness must join initial connectivity without requiring a separate Connect");
        Ensure(client.CreateProxy<IOrdersContract>().Service is OrdersProxy,
            "observing the exact handshake hash must preserve local contract ownership");
    }

    [Test]
    public async Task MatchingReadyManifestShouldCompleteSynchronouslyWithoutReconnecting()
    {
        var transport = new TestClientTransportFactory();
        await using var client = CreateBuilder().UseTransport(transport).Build();
        await client.ConnectAsync();

        var wait = client.WaitForRemoteContractAsync(OrdersContractId, MatchingHash);

        Ensure(wait.IsCompletedSuccessfully,
            "an already visible exact contract identity must complete without asynchronous scheduling");
        await wait;
        Ensure(transport.ConnectCount == 1, "readiness observation must not force reconnection");
    }

    [Test]
    public async Task MissingReadyContractShouldWaitForLaterManifestWithoutBlockingLocalFactory()
    {
        var transport = new TestClientTransportFactory(contractManifest: []);
        await using var client = CreateBuilder().UseTransport(transport).Build();
        await client.ConnectAsync();

        var proxy = client.CreateProxy<IOrdersContract>();
        var service = proxy.Service;
        var waiter = client.WaitForRemoteContractAsync(OrdersContractId, MatchingHash).AsTask();
        Ensure(!waiter.IsCompleted, "Ready transport alone must not satisfy missing remote identity");
        await PublishAndFenceAsync(transport.Connection, 1, [new(OrdersContractId, MatchingHash)]);
        await waiter.WaitAsync(RaceCoordinationTimeout);

        Ensure(service is OrdersProxy && ReferenceEquals(service, proxy.Service),
            "local proxy creation and lifetime must be independent of the later remote registration");
        Ensure(transport.ConnectCount == 1, "manifest propagation must preserve the existing connection");
    }

    [Test]
    public async Task ExistingWrongHashShouldFailClosedWithoutWaitingForAnotherGeneration()
    {
        var transport = new TestClientTransportFactory(contractManifest: [new(OrdersContractId, WrongHash)]);
        await using var client = CreateBuilder().UseTransport(transport).Build();
        await client.ConnectAsync();

        var failure = await CaptureExceptionAsync(client.WaitForRemoteContractAsync(OrdersContractId, MatchingHash)
            .AsTask().WaitAsync(RaceCoordinationTimeout));

        Ensure(failure is SharpLinkException { Code: SharpLinkErrorCode.FailedPrecondition },
            "an advertised incompatible hash must fail closed instead of being treated as propagation delay");
        Ensure(client.ClusterState == SharpLinkClusterState.Ready && transport.ConnectCount == 1,
            "a failed identity observation must leave transport ownership and connectivity unchanged");
    }

    [Test]
    public async Task LaterWrongHashShouldTerminateAMissingContractWait()
    {
        var transport = new TestClientTransportFactory(contractManifest: []);
        await using var client = CreateBuilder().UseTransport(transport).Build();
        await client.ConnectAsync();
        var waiter = client.WaitForRemoteContractAsync(OrdersContractId, MatchingHash).AsTask();

        await PublishAndFenceAsync(transport.Connection, 1, [new(OrdersContractId, WrongHash)]);
        var failure = await CaptureExceptionAsync(waiter.WaitAsync(RaceCoordinationTimeout));

        Ensure(failure is SharpLinkException { Code: SharpLinkErrorCode.FailedPrecondition },
            "a new manifest with the wrong hash must wake the waiter with a permanent identity failure");
    }

    [Test]
    public async Task CancelingOneContractWaitShouldLeavePeerWaitAndConnectionActive()
    {
        var transport = new TestClientTransportFactory(contractManifest: []);
        await using var client = CreateBuilder().UseTransport(transport).Build();
        await client.ConnectAsync();
        using var cancellation = new CancellationTokenSource();
        var canceled = client.WaitForRemoteContractAsync(OrdersContractId, MatchingHash, cancellation.Token).AsTask();
        var surviving = client.WaitForRemoteContractAsync(OrdersContractId, MatchingHash).AsTask();

        cancellation.Cancel();
        var failure = await CaptureExceptionAsync(canceled.WaitAsync(RaceCoordinationTimeout));
        Ensure(failure is OperationCanceledException canceledException &&
               canceledException.CancellationToken == cancellation.Token,
            "caller cancellation must retain its token and cancel only that observation");
        Ensure(!surviving.IsCompleted && client.ClusterState == SharpLinkClusterState.Ready,
            "a peer observation and Ready connection must survive cancellation");
        await PublishAndFenceAsync(transport.Connection, 1, [new(OrdersContractId, MatchingHash)]);
        await surviving.WaitAsync(RaceCoordinationTimeout);
    }

    [Test]
    public async Task StoppingShouldWakeAMissingContractWaitWithConnectionClosed()
    {
        var transport = new TestClientTransportFactory(contractManifest: []);
        await using var client = CreateBuilder().UseTransport(transport).Build();
        await client.ConnectAsync();
        var waiter = client.WaitForRemoteContractAsync(OrdersContractId, MatchingHash).AsTask();
        Ensure(!waiter.IsCompleted, "missing identity must leave an active observation to terminate");

        await client.StopAsync();
        var failure = await CaptureExceptionAsync(waiter.WaitAsync(RaceCoordinationTimeout));

        Ensure(failure is SharpLinkException { Code: SharpLinkErrorCode.ConnectionClosed },
            "Stop must terminate remote identity observations using the connection-closed taxonomy");
    }

    [Test]
    public async Task OlderManifestShouldNotRestoreAnUnregisteredContract()
    {
        var transport = new TestClientTransportFactory();
        await using var client = CreateBuilder().UseTransport(transport).Build();
        await client.ConnectAsync();
        await PublishAndFenceAsync(transport.Connection, 2, []);
        var waiter = client.WaitForRemoteContractAsync(OrdersContractId, MatchingHash).AsTask();
        Ensure(!waiter.IsCompleted, "an unregister manifest must affect new observations immediately");

        await PublishAndFenceAsync(transport.Connection, 1, [new(OrdersContractId, MatchingHash)]);
        Ensure(!waiter.IsCompleted, "an older generation must not restore an unregistered identity");
        await PublishAndFenceAsync(transport.Connection, 3, [new(OrdersContractId, MatchingHash)]);
        await waiter.WaitAsync(RaceCoordinationTimeout);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ExactAndReplacementWaitsShouldObserveOnlyPublishedReadySessions(bool incompatible)
    {
        var matching = new TestClientTransportFactory();
        var candidate = new TestClientTransportFactory(
            contractManifest: incompatible ? [new(OrdersContractId, WrongHash)] : []);
        var first = Endpoint("first", 5001);
        var updates = Channel.CreateUnbounded<SharpLinkEndpointSnapshot>();
        var resolver = new DelegateSharpLinkEndpointResolver(
            _ => ValueTask.FromResult(new SharpLinkEndpointSnapshot(1, [first])), updates.Reader.ReadAllAsync);
        var staged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var arrivals = 0;
        await using var client = CreateBuilder().DisableImplicitContractBinding()
            .UseEndpointResolver(resolver, endpoint => endpoint.Id == first.Id ? matching : candidate)
            .UseCluster(options =>
            {
                options.MinReadyEndpoints = options.MaxConnections = 2;
                options.MaxConnectionsPerEndpoint = 1;
            })
            .UseBeforeReadyPublicationTestHook(token =>
            {
                if (Interlocked.Increment(ref arrivals) == 1)
                    return ValueTask.CompletedTask;
                staged.TrySetResult();
                return new ValueTask(release.Task.WaitAsync(token));
            }).Build();
        using var guard = new CancellationTokenSource(RaceCoordinationTimeout);
        var ct = guard.Token;
        await client.WaitForRemoteContractAsync(OrdersContractId, MatchingHash, ct);
        await updates.Writer.WriteAsync(new(2, [first, Endpoint("candidate", 5002)]), ct);
        var previous = new RpcHash128(3, 4);
        try
        {
            await staged.Task.WaitAsync(ct);
            Ensure(client.GetReadinessSnapshot().ReadyConnections == 1, "the second handshake is still staged");
            var current = client.WaitForRemoteContractAsync(OrdersContractId, MatchingHash, ct).AsTask();
            var replacing = client.WaitForRemoteContractAsync(OrdersContractId, MatchingHash, previous, ct).AsTask();
            Ensure(current.IsCompletedSuccessfully && replacing.IsCompletedSuccessfully,
                "an unpublished catalog must neither block the first peer nor report a mismatch");
        }
        finally { release.TrySetResult(); }

        await client.WaitForReadinessAsync(2, ct);
        var exact = client.WaitForRemoteContractAsync(OrdersContractId, MatchingHash, ct).AsTask();
        var replacement = client.WaitForRemoteContractAsync(OrdersContractId, MatchingHash, previous, ct).AsTask();
        if (incompatible)
        {
            Ensure(await CaptureExceptionAsync(exact) is SharpLinkException { Code: SharpLinkErrorCode.FailedPrecondition } &&
                await CaptureExceptionAsync(replacement) is SharpLinkException { Code: SharpLinkErrorCode.FailedPrecondition },
                "both barriers must reject a third hash once the candidate is Ready");
        }
        else
            Ensure(!exact.IsCompleted && !replacement.IsCompleted, "a missing Ready declaration must block both barriers");

        var rollover = client.WaitForRemoteContractAsync(OrdersContractId, MatchingHash, WrongHash, ct).AsTask();
        Ensure(!rollover.IsCompleted, "the known previous hash or an absent declaration must wait");
        Ensure(client.GetVersionConnections().Single(peer => peer.EndpointId == "candidate")
            .TryGetConnection(out var retiring) && retiring.TryReserveExactCallAdmission() && retiring.TryBeginUntrackedCall(),
            "keep the second session physically alive during removal");
        try
        {
            await updates.Writer.WriteAsync(new(3, [first]), ct);
            await rollover;
            if (!incompatible)
                await Task.WhenAll(exact, replacement);
            Ensure(retiring.Session.IsConnected && !retiring.CanAcceptCalls &&
                client.GetReadinessSnapshot().ReadyConnections == 1,
                "removal wakes the barriers before the draining session closes");
        }
        finally { retiring.EndUntrackedCall(); }
    }

    [Test]
    public async Task ReadinessShouldRequireEveryCurrentlyReadyEndpointToAdvertiseExactIdentity()
    {
        var matching = new TestClientTransportFactory();
        var missing = new TestClientTransportFactory(contractManifest: []);
        await using var client = CreateBuilder()
            .UseEndpoints([Endpoint("matching", 5001), Endpoint("missing", 5002)],
                endpoint => endpoint.Id == "matching" ? matching : missing)
            .Build();
        await client.WaitForReadinessAsync(2).AsTask().WaitAsync(RaceCoordinationTimeout);

        var waiter = client.WaitForRemoteContractAsync(OrdersContractId, MatchingHash).AsTask();
        Ensure(!waiter.IsCompleted, "one matching endpoint must not hide another Ready endpoint's missing identity");
        await PublishAndFenceAsync(missing.Connection, 1, [new(OrdersContractId, MatchingHash)]);
        await waiter.WaitAsync(RaceCoordinationTimeout);
        Ensure(client.CreateProxy<IOrdersContract>().Service is OrdersProxy,
            "the completed cohort observation must preserve the original local registration");
    }

    [Test]
    public async Task MissingEndpointShouldNotHideAnotherReadyEndpointsWrongHash()
    {
        var missing = new TestClientTransportFactory(contractManifest: []);
        var wrong = new TestClientTransportFactory(contractManifest: [new(OrdersContractId, WrongHash)]);
        await using var client = CreateBuilder()
            .UseEndpoints([Endpoint("missing", 5001), Endpoint("wrong", 5002)],
                endpoint => endpoint.Id == "missing" ? missing : wrong)
            .Build();
        await client.WaitForReadinessAsync(2).AsTask().WaitAsync(RaceCoordinationTimeout);

        var failure = await CaptureExceptionAsync(client.WaitForRemoteContractAsync(OrdersContractId, MatchingHash)
            .AsTask().WaitAsync(RaceCoordinationTimeout));

        Ensure(failure is SharpLinkException { Code: SharpLinkErrorCode.FailedPrecondition },
            "a missing identity must not turn another Ready endpoint's incompatibility into an indefinite wait");
    }

    [Test]
    public async Task ACompletedObservationShouldNotPromiseLaterPrepareSurvivesUnregister()
    {
        var transport = new TestClientTransportFactory();
        await using var client = CreateBuilder().UseTransport(transport).Build();
        await client.WaitForRemoteContractAsync(OrdersContractId, MatchingHash);
        await PublishAndFenceAsync(transport.Connection, 1, []);

        var proxy = client.CreateProxy<IOrdersContract>();
        Ensure(proxy.Service is OrdersProxy,
            "remote unregister must not erase the issuer's local generated registration");
        var failure = await CaptureExceptionAsync(proxy.PrepareAsync(TimeSpan.FromSeconds(2)).AsTask());

        Ensure(failure is SharpLinkException { Code: SharpLinkErrorCode.FailedPrecondition },
            "readiness is an observation, not an identity lease; later Prepare must still reject unregister");
    }

    [Test]
    public async Task ReconnectShouldWakePendingObservationAndUseNewSessionsInitialGeneration()
    {
        await using var transport = new ReconnectingTransportFactory();
        await using var client = CreateBuilder().UseTransport(transport).Build();
        await client.ConnectAsync();
        await PublishAndFenceAsync(transport.First, 9, []);
        var waiter = client.WaitForRemoteContractAsync(OrdersContractId, MatchingHash).AsTask();

        await transport.First.DisposeAsync();
        await transport.ReconnectStarted.Task.WaitAsync(RaceCoordinationTimeout);
        Ensure(!waiter.IsCompleted, "a disconnected missing session must not complete the pending observation");
        transport.ReleaseReconnect();
        await waiter.WaitAsync(RaceCoordinationTimeout);

        Ensure(transport.ConnectCount == 2 && client.ClusterState == SharpLinkClusterState.Ready,
            "the same observation must survive reconnect and accept the new session's generation zero manifest");
        Ensure(client.WaitForRemoteContractAsync(OrdersContractId, MatchingHash).IsCompletedSuccessfully,
            "retired session generation nine must not suppress the new session's matching initial manifest");
    }

    [Test]
    public async Task EmptyHashAndEntryCancellationShouldFailBeforeStartingConnectivity()
    {
        var transport = new TestClientTransportFactory();
        await using var client = CreateBuilder().UseTransport(transport).Build();
        var emptyFailure = await CaptureExceptionAsync(Task.Run(async () =>
            await client.WaitForRemoteContractAsync(OrdersContractId, default)));
        var zeroIdFailure = await CaptureExceptionAsync(Task.Run(async () =>
            await client.WaitForRemoteContractAsync(0, MatchingHash)));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var canceledFailure = await CaptureExceptionAsync(Task.Run(async () =>
            await client.WaitForRemoteContractAsync(OrdersContractId, MatchingHash, cancellation.Token)));

        Ensure(emptyFailure is ArgumentException { ParamName: "rpcAssemblyHash" },
            "an exact nonempty identity must be required before any connectivity work");
        Ensure(zeroIdFailure is ArgumentOutOfRangeException { ParamName: "contractId" },
            "a zero contract ID cannot exist in a manifest and must be rejected at entry");
        Ensure(canceledFailure is OperationCanceledException && transport.ConnectCount == 0,
            "entry cancellation must be observed without starting the client");
    }

    [Test]
    public async Task ExplicitPreviousHashShouldRemainPendingUntilTargetHashArrives()
    {
        var transport = new TestClientTransportFactory(contractManifest: [new(OrdersContractId, WrongHash)]);
        await using var client = CreateBuilder().UseTransport(transport).Build();
        await client.ConnectAsync();

        var waiter = client.WaitForRemoteContractAsync(OrdersContractId, MatchingHash, WrongHash).AsTask();
        Ensure(!waiter.IsCompleted, "the explicitly identified previous hash represents pending replacement propagation");
        await PublishAndFenceAsync(transport.Connection, 1, [new(OrdersContractId, MatchingHash)]);
        await waiter.WaitAsync(RaceCoordinationTimeout);

        Ensure(client.WaitForRemoteContractAsync(OrdersContractId, MatchingHash).IsCompletedSuccessfully &&
               transport.ConnectCount == 1,
            "the target hash must unblock replacement observation on the original connection");
    }

    [Test]
    public async Task ExplicitPreviousHashShouldNotPermitAnUnrelatedThirdHash()
    {
        var transport = new TestClientTransportFactory(contractManifest: [new(OrdersContractId, WrongHash)]);
        await using var client = CreateBuilder().UseTransport(transport).Build();
        await client.ConnectAsync();
        var waiter = client.WaitForRemoteContractAsync(OrdersContractId, MatchingHash, WrongHash).AsTask();

        await PublishAndFenceAsync(transport.Connection, 1, [new(OrdersContractId, new RpcHash128(3, 4))]);
        var failure = await CaptureExceptionAsync(waiter.WaitAsync(RaceCoordinationTimeout));

        Ensure(failure is SharpLinkException { Code: SharpLinkErrorCode.FailedPrecondition },
            "only the explicitly known previous identity may be pending; a third identity must fail closed");
    }

    [Test]
    public async Task SamePreviousAndTargetHashShouldCompleteWithoutWaitingForAnotherGeneration()
    {
        var transport = new TestClientTransportFactory();
        await using var client = CreateBuilder().UseTransport(transport).Build();
        await client.ConnectAsync();

        var waiter = client.WaitForRemoteContractAsync(OrdersContractId, MatchingHash, MatchingHash);

        Ensure(waiter.IsCompletedSuccessfully,
            "the barrier observes exact wire identity and must not imply a registry replacement generation acknowledgement");
        await waiter;
    }

    [Test]
    public async Task ReplacementCancellationShouldLeaveAnotherReplacementObservationActive()
    {
        var transport = new TestClientTransportFactory(contractManifest: [new(OrdersContractId, WrongHash)]);
        await using var client = CreateBuilder().UseTransport(transport).Build();
        await client.ConnectAsync();
        using var cancellation = new CancellationTokenSource();
        var canceled = client.WaitForRemoteContractAsync(OrdersContractId, MatchingHash, WrongHash, cancellation.Token).AsTask();
        var surviving = client.WaitForRemoteContractAsync(OrdersContractId, MatchingHash, WrongHash).AsTask();

        cancellation.Cancel();
        var failure = await CaptureExceptionAsync(canceled.WaitAsync(RaceCoordinationTimeout));
        Ensure(failure is OperationCanceledException canceledException &&
               canceledException.CancellationToken == cancellation.Token && !surviving.IsCompleted,
            "replacement cancellation must remain private to its caller rather than release or cancel peer observations");
        await PublishAndFenceAsync(transport.Connection, 1, [new(OrdersContractId, MatchingHash)]);
        await surviving.WaitAsync(RaceCoordinationTimeout);
    }

    [Test]
    public async Task ReplacementEntryValidationShouldRejectZeroIdAndEmptyHashesBeforeConnectivity()
    {
        var transport = new TestClientTransportFactory();
        await using var client = CreateBuilder().UseTransport(transport).Build();
        var zeroIdFailure = await CaptureExceptionAsync(Task.Run(async () =>
            await client.WaitForRemoteContractAsync(0, MatchingHash, WrongHash)));
        var emptyTargetFailure = await CaptureExceptionAsync(Task.Run(async () =>
            await client.WaitForRemoteContractAsync(OrdersContractId, default(RpcHash128), WrongHash)));
        var emptyPreviousFailure = await CaptureExceptionAsync(Task.Run(async () =>
            await client.WaitForRemoteContractAsync(OrdersContractId, MatchingHash, default(RpcHash128))));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var canceledFailure = await CaptureExceptionAsync(Task.Run(async () =>
            await client.WaitForRemoteContractAsync(OrdersContractId, MatchingHash, WrongHash, cancellation.Token)));

        Ensure(zeroIdFailure is ArgumentOutOfRangeException { ParamName: "contractId" } &&
               emptyTargetFailure is ArgumentException { ParamName: "rpcAssemblyHash" } &&
               emptyPreviousFailure is ArgumentException { ParamName: "previousRpcAssemblyHash" },
            "replacement must reject impossible IDs and require both exact nonempty hashes");
        Ensure(canceledFailure is OperationCanceledException && transport.ConnectCount == 0,
            "replacement entry cancellation must not start connectivity");
    }

    [Test]
    public async Task ScopedReplacementObservationShouldForwardExplicitPreviousHashToSelectedChild()
    {
        var transport = new TestClientTransportFactory(contractManifest: [new(OrdersContractId, WrongHash)]);
        await using var client = CreateStaticBuilder()
            .AddCluster("orders", child => child.UseTransport(transport))
            .Build();
        await client.StartAsync();
        await client.WaitForReadyAsync("orders").AsTask().WaitAsync(RaceCoordinationTimeout);

        var waiter = client.WaitForRemoteContractAsync("orders", OrdersContractId, MatchingHash, WrongHash).AsTask();
        Ensure(!waiter.IsCompleted, "the selected child's known previous identity must remain pending");
        await PublishAndFenceAsync(transport.Connection, 1, [new(OrdersContractId, MatchingHash)]);
        await waiter.WaitAsync(RaceCoordinationTimeout);
        Ensure(client.CreateProxy<IOrdersContract>().Service is OrdersProxy orders &&
               ReferenceEquals(orders.Channel.RuntimeContext, GetChildClient(client, "orders").RuntimeContext),
            "observing the new hash must preserve the selected child's published local route");
    }

    [Test]
    public async Task ScopedClusterObservationShouldIgnoreAnotherClustersBlockedConnectivity()
    {
        var blocked = new BlockingTransportFactory();
        await using var client = CreateStaticBuilder()
            .AddCluster("orders", child => child.UseTransport(new TestClientTransportFactory()))
            .AddCluster("unrelated", child => child.UseTransport(blocked),
                slot => slot.AllowDynamicContracts = true)
            .Build();
        await client.StartAsync();
        await blocked.ConnectStarted.Task.WaitAsync(RaceCoordinationTimeout);

        await client.WaitForRemoteContractAsync("orders", OrdersContractId, MatchingHash)
            .AsTask().WaitAsync(RaceCoordinationTimeout);

        Ensure(RequireStatus(client, "unrelated").RuntimeState != SharpLinkClusterState.Ready,
            "a selected cluster's exact identity must not depend on unrelated cluster connectivity");
        Ensure(client.CreateProxy<IOrdersContract>().Service is OrdersProxy orders &&
               ReferenceEquals(orders.Channel.RuntimeContext, GetChildClient(client, "orders").RuntimeContext),
            "the unchanged route must capture the matching selected child");
    }

    [Test]
    public async Task ClusterRemovalShouldEndOldObservationBeforeSameKeyIsAddedAgain()
    {
        var missing = new TestClientTransportFactory(contractManifest: []);
        await using var client = CreateStaticBuilder()
            .AddCluster("orders", child => child.UseTransport(missing))
            .Build();
        await client.StartAsync();
        await client.WaitForReadyAsync("orders").AsTask().WaitAsync(RaceCoordinationTimeout);
        var oldWait = client.WaitForRemoteContractAsync("orders", OrdersContractId, MatchingHash).AsTask();

        var removal = await client.RemoveClusterAsync("orders", RaceCoordinationTimeout);
        Ensure(removal.Succeeded && removal.ReferencesReleased, "the selected child must finish retirement");
        var addition = await AddClusterWithFixedDiscoveryAsync(client, "orders",
            child => child.UseTransport(new TestClientTransportFactory()));
        Ensure(addition.Succeeded, "the same cluster key must support a distinct child lifetime");
        await client.WaitForRemoteContractAsync("orders", OrdersContractId, MatchingHash)
            .AsTask().WaitAsync(RaceCoordinationTimeout);
        var oldFailure = await CaptureExceptionAsync(oldWait.WaitAsync(RaceCoordinationTimeout));

        Ensure(oldFailure is SharpLinkException { Code: SharpLinkErrorCode.ConnectionClosed },
            "a pending scoped observation must terminate with its removed child rather than migrate to a new slot");
    }

    private static SharpLinkClientBuilder CreateBuilder()
        => SharpLinkClientBuilder.Create()
            .UseGeneratedManifestSource(new FixedGeneratedManifestSource([Manifest.Instance]))
            .DisableRequestTimeout();

    private static async Task PublishAndFenceAsync(
        TestTransportConnection connection,
        long generation,
        KeyValuePair<long, RpcHash128>[] contracts)
    {
        using var payload = new PooledByteBufferWriter();
        ProtocolV2ContractManifestCodec.Write(payload,
            new ProtocolV2ContractManifest(generation, contracts), new SharpLinkProtocolOptions());
        await connection.InjectFrameAsync(ProtocolV2FrameType.ContractManifest,
            ProtocolV2FrameFlags.None, 0, payload.WrittenMemory);
        var timestamp = new byte[sizeof(long)];
        BinaryPrimitives.WriteInt64LittleEndian(timestamp, ObservationContractId);
        await connection.InjectFrameAsync(ProtocolV2FrameType.Ping,
            ProtocolV2FrameFlags.None, 0, timestamp);
        var pong = await connection.WaitForSentFrame(ProtocolV2FrameType.Pong).WaitAsync(RaceCoordinationTimeout);
        Ensure(BinaryPrimitives.ReadInt64LittleEndian(pong.Payload) == ObservationContractId,
            "the ordered Pong proves the preceding manifest was processed without polling readiness state");
    }

    private sealed class ReconnectingTransportFactory : IClientTransportFactory
    {
        private readonly TestTransportConnection _second = new();
        private readonly TaskCompletionSource _reconnectRelease =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _connectCount;
        internal TestTransportConnection First { get; } = new();
        internal TaskCompletionSource ReconnectStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int ConnectCount => Volatile.Read(ref _connectCount);

        public async ValueTask<ITransportConnection> ConnectAsync(CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _connectCount) == 1)
            {
                await First.InjectSuccessfulHandshakeAsync(contractManifest: [], cancellationToken: cancellationToken);
                return First;
            }
            ReconnectStarted.TrySetResult();
            await _reconnectRelease.Task.WaitAsync(cancellationToken);
            await _second.InjectSuccessfulHandshakeAsync(
                contractManifest: [new KeyValuePair<long, RpcHash128>(OrdersContractId, MatchingHash)],
                cancellationToken: cancellationToken);
            return _second;
        }

        internal void ReleaseReconnect() => _reconnectRelease.TrySetResult();

        public async ValueTask DisposeAsync()
        {
            _reconnectRelease.TrySetResult();
            await First.DisposeAsync();
            await _second.DisposeAsync();
        }
    }
}
