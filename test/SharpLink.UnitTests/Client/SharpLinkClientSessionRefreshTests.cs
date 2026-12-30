using System.Buffers.Binary;
using SharpLink.Client;

namespace SharpLink.UnitTests.Client;

[NotInParallel]
public sealed class SharpLinkClientSessionRefreshTests
{
    [Test]
    public async Task FixedRefreshShouldReplaceBeforeRetireAndDrainInflightCall()
    {
        var factory = new RefreshTransportFactory();
        await using var client = ClientBuilderTestHelper.Build(
            factory,
            builder => builder.UseConnectionPool(options =>
            {
                options.MinConnections = 1;
                options.MaxConnections = 1;
            }));
        await client.ConnectAsync();
        Ensure(client.ReadyConnectionCount == 1 && factory.ConnectCount == 1,
            $"fixed test must start with one Ready physical connection; ready={client.ReadyConnectionCount}, connects={factory.ConnectCount}");
        var source = factory.GetConnection(0);
        var sourceSite = await ClientInvokerTestHelper.PrepareAsync(client, source);
        var serverInstanceId = Guid.NewGuid();

        await InjectRefreshAsync(source, serverInstanceId, 2);
        await WaitForReplacementStartAsync(factory, client, "fixed");

        Ensure(client.ReadyConnectionCount == 1,
            $"the old fixed connection must remain Ready while its replacement is still connecting; ready={client.ReadyConnectionCount}");

        var inflight = ClientInvokerTestHelper.InvokeUnaryAsync(client, prepared: sourceSite).AsTask();
        var inflightRequest = await WaitForBoundRequestAsync(source, sourceSite);

        await InjectRefreshAsync(source, serverInstanceId, 2);
        await InjectRefreshAsync(source, serverInstanceId, 1);
        Ensure(factory.ConnectCount == 2,
            "stale and duplicate requests for one source must share the in-flight replacement");

        await ReleaseReplacementAndWaitForEligibilityCutAsync(factory, client, "fixed");
        var replacement = factory.GetConnection(1);

        Ensure(client.ReadyConnectionCount == 1,
            $"replacement publication must atomically swap Ready eligibility instead of overshooting the pool; ready={client.ReadyConnectionCount}");

        try
        {
            await ClientInvokerTestHelper.InvokeUnaryAsync(client, prepared: sourceSite).AsTask()
                .WaitAsync(TimeSpan.FromSeconds(2));
            throw new InvalidOperationException("a previously prepared site must not route a new call after the eligibility swap");
        }
        catch (SharpLinkException exception) when (exception.Code == SharpLinkErrorCode.Unavailable)
        {
        }

        var replacementSite = await ClientInvokerTestHelper.PreparePublishedAsync(client, replacement, TimeSpan.FromSeconds(3));
        Ensure(replacementSite.Ack.Authority != sourceSite.Ack.Authority,
            "the replacement must acquire binding authority independent from its source");
        var next = ClientInvokerTestHelper.InvokeUnaryAsync(client, prepared: replacementSite).AsTask();
        var nextRequest = await WaitForBoundRequestAsync(replacement, replacementSite);
        await replacement.InjectInt32ResponseAsync(unchecked((long)nextRequest), 29);
        Ensure(await next.WaitAsync(TimeSpan.FromSeconds(2)) == 29,
            "new work after explicit preparation must use the replacement connection");

        await source.InjectInt32ResponseAsync(unchecked((long)inflightRequest), 17);
        Ensure(await inflight.WaitAsync(TimeSpan.FromSeconds(2)) == 17,
            "work accepted before the Ready swap must drain successfully on the old connection");

        Ensure(!await factory.WaitForThirdConnectAsync(TimeSpan.FromMilliseconds(250)),
            "coalesced refresh debt must not create another replacement after the first replacement converges");
    }

    [Test]
    public async Task StaticRefreshShouldPreserveSourceEndpointAffinityAndReadyCapacity()
    {
        var firstFactory = new RefreshTransportFactory();
        var secondFactory = new RefreshTransportFactory();
        var firstEndpoint = CreateEndpoint("first", 5001);
        var secondEndpoint = CreateEndpoint("second", 5002);
        await using var client = ClientBuilderTestHelper.BuildStatic(
        [
            new StaticEndpointConfiguration(firstEndpoint, firstFactory),
            new StaticEndpointConfiguration(secondEndpoint, secondFactory)
        ],
        ConfigureTwoEndpointCluster);
        await client.ConnectAsync();
        await WaitForReadyCountAsync(client, 2, "static");

        Ensure(firstFactory.ConnectCount == 1 && secondFactory.ConnectCount == 1,
            $"static topology should begin with one Ready connection per source endpoint; ready={client.ReadyConnectionCount}, first={firstFactory.ConnectCount}, second={secondFactory.ConnectCount}");

        await InjectRefreshAsync(firstFactory.GetConnection(0), Guid.NewGuid(), 2);
        await WaitForReplacementStartAsync(firstFactory, client, "static");

        Ensure(client.ReadyConnectionCount == 2,
            $"a static source must stay Ready while its same-endpoint replacement is connecting; ready={client.ReadyConnectionCount}");
        Ensure(secondFactory.ConnectCount == 1,
            "static refresh must not migrate replacement work to another endpoint");

        await ReleaseReplacementAndWaitForEligibilityCutAsync(firstFactory, client, "static");

        Ensure(client.ReadyConnectionCount == 2,
            $"static refresh must preserve the published Ready connection count after the swap; ready={client.ReadyConnectionCount}");
        Ensure(firstFactory.ConnectCount == 2 && secondFactory.ConnectCount == 1,
            "static replacement must retain exact source-endpoint transport ownership");
    }

    [Test]
    public async Task DynamicRefreshShouldPreserveCurrentEndpointGenerationAffinity()
    {
        var firstFactory = new RefreshTransportFactory();
        var secondFactory = new RefreshTransportFactory();
        var firstEndpoint = CreateEndpoint("first", 5001);
        var secondEndpoint = CreateEndpoint("second", 5002);
        var resolver = new DelegateSharpLinkEndpointResolver(
            _ => ValueTask.FromResult(new SharpLinkEndpointSnapshot(1, [firstEndpoint, secondEndpoint])),
            pollingInterval: TimeSpan.FromHours(1));
        var factories = new Dictionary<string, RefreshTransportFactory>(StringComparer.Ordinal)
        {
            [firstEndpoint.Id] = firstFactory,
            [secondEndpoint.Id] = secondFactory
        };
        await using var client = ClientBuilderTestHelper.BuildDynamic(
            resolver,
            endpoint => factories[endpoint.Id],
            ConfigureTwoEndpointCluster);
        await client.ConnectAsync();
        await WaitForReadyCountAsync(client, 2, "dynamic");

        Ensure(firstFactory.ConnectCount == 1 && secondFactory.ConnectCount == 1,
            $"dynamic topology should begin with one Ready connection per current endpoint generation; ready={client.ReadyConnectionCount}, first={firstFactory.ConnectCount}, second={secondFactory.ConnectCount}");

        await InjectRefreshAsync(firstFactory.GetConnection(0), Guid.NewGuid(), 2);
        await WaitForReplacementStartAsync(firstFactory, client, "dynamic");

        Ensure(client.ReadyConnectionCount == 2,
            $"a dynamic source must stay Ready until its replacement for the same generation is Ready; ready={client.ReadyConnectionCount}");
        Ensure(secondFactory.ConnectCount == 1,
            "dynamic refresh must not move replacement work to a different endpoint generation");

        await ReleaseReplacementAndWaitForEligibilityCutAsync(firstFactory, client, "dynamic");

        Ensure(client.ReadyConnectionCount == 2,
            $"dynamic refresh must preserve Ready capacity across replacement publication; ready={client.ReadyConnectionCount}");
        Ensure(firstFactory.ConnectCount == 2 && secondFactory.ConnectCount == 1,
            "dynamic replacement must retain exact current endpoint-generation ownership");
    }

    private static void ConfigureTwoEndpointCluster(SharpLinkClientBuilder builder)
        => builder.UseCluster(options =>
        {
            options.MinReadyEndpoints = 2;
            options.MaxConnections = 2;
            options.MaxConnectionsPerEndpoint = 1;
            options.MaxRetiringConnections = 2;
        });

    private static async Task<ulong> WaitForBoundRequestAsync(
        TestTransportConnection transport, SharpLinkClient.PreparedBindingSite site)
    {
        var request = await transport.WaitForSentFrame(ProtocolV2FrameType.Request)
            .WaitAsync(TimeSpan.FromSeconds(2));
        var method = Array.Find(site.Ack.Routes!, static entry => entry.MethodId == 2);
        Ensure(method.RouteId.IsValid && BinaryPrimitives.ReadUInt64LittleEndian(request.Payload) == method.RouteId.RawValue,
            "the outbound Request must carry the unary route confirmed on its physical connection");
        return request.Header.RequestId;
    }

    private static SharpLinkEndpoint CreateEndpoint(string id, int port)
        => new()
        {
            Id = id,
            Address = new SharpLinkTcpAddress("127.0.0.1", port)
        };

    private static async Task InjectRefreshAsync(
        TestTransportConnection connection,
        Guid serverInstanceId,
        ulong generation)
    {
        var writer = new PooledByteBufferWriter();
        ProtocolV2PayloadCodec.WriteSessionRefreshRequested(
            writer,
            new ProtocolV2SessionRefreshRequested(serverInstanceId, generation));
        await connection.InjectFrameAsync(
            ProtocolV2FrameType.SessionRefreshRequested,
            ProtocolV2FrameFlags.None,
            0,
            writer.WrittenMemory);
    }

    private static async Task WaitForReplacementStartAsync(
        RefreshTransportFactory factory,
        SharpLinkClient client,
        string topology)
    {
        try
        {
            await factory.ReplacementStarted.WaitAsync(TimeSpan.FromSeconds(3));
        }
        catch (TimeoutException exception)
        {
            throw new InvalidOperationException(
                $"{topology} refresh did not start a replacement; ready={client.ReadyConnectionCount}, connects={factory.ConnectCount}, state={client.ClusterState}",
                exception);
        }
    }

    private static async Task ReleaseReplacementAndWaitForEligibilityCutAsync(
        RefreshTransportFactory factory,
        SharpLinkClient client,
        string topology)
    {
        var cut = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client._afterSessionRefreshEligibilitySwapTestHook = () => cut.TrySetResult();
        try
        {
            factory.ReleaseReplacement();
            await cut.Task.WaitAsync(TimeSpan.FromSeconds(3));
        }
        catch (TimeoutException exception)
        {
            throw new InvalidOperationException(
                $"{topology} replacement became transport-ready but did not commit its eligibility cut; ready={client.ReadyConnectionCount}, connects={factory.ConnectCount}, state={client.ClusterState}",
                exception);
        }
        finally
        {
            client._afterSessionRefreshEligibilitySwapTestHook = null;
        }
    }

    private static async Task WaitForReadyCountAsync(
        SharpLinkClient client,
        int expected,
        string topology)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(3);
        while (DateTime.UtcNow < deadline)
        {
            if (client.ReadyConnectionCount == expected)
                return;
            await Task.Delay(10);
        }

        throw new InvalidOperationException(
            $"{topology} topology did not publish the expected Ready connection count; expected={expected}, actual={client.ReadyConnectionCount}, state={client.ClusterState}");
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private sealed class RefreshTransportFactory : IClientTransportFactory
    {
        private readonly Lock _gate = new();
        private readonly List<TestTransportConnection> _connections = [];
        private readonly TaskCompletionSource<bool> _replacementStarted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _thirdConnectStarted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _releaseReplacement =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _connectCount;

        internal int ConnectCount => Volatile.Read(ref _connectCount);
        internal Task ReplacementStarted => _replacementStarted.Task;

        public async ValueTask<ITransportConnection> ConnectAsync(CancellationToken cancellationToken = default)
        {
            var ordinal = Interlocked.Increment(ref _connectCount);
            var connection = new TestTransportConnection();
            lock (_gate)
                _connections.Add(connection);

            try
            {
                if (ordinal >= 2)
                {
                    _replacementStarted.TrySetResult(true);
                    if (ordinal >= 3)
                        _thirdConnectStarted.TrySetResult(true);
                    await _releaseReplacement.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                }

                await connection.InjectSuccessfulHandshakeAsync(
                    ProtocolV2Capabilities.SessionRefresh,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                return connection;
            }
            catch
            {
                await connection.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        internal TestTransportConnection GetConnection(int index)
        {
            lock (_gate)
                return _connections[index];
        }

        internal void ReleaseReplacement() => _releaseReplacement.TrySetResult(true);

        internal async Task<bool> WaitForThirdConnectAsync(TimeSpan timeout)
        {
            using var cancellation = new CancellationTokenSource(timeout);
            try
            {
                await _thirdConnectStarted.Task.WaitAsync(cancellation.Token).ConfigureAwait(false);
                return true;
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                return false;
            }
        }

        public async ValueTask DisposeAsync()
        {
            TestTransportConnection[] connections;
            lock (_gate)
                connections = [.. _connections];
            for (var index = 0; index < connections.Length; index++)
                await connections[index].DisposeAsync().ConfigureAwait(false);
        }
    }
}
