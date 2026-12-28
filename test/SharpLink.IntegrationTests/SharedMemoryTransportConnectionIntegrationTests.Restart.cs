namespace SharpLink.IntegrationTests;

public partial class SharedMemoryTransportConnectionIntegrationTests
{
    [Test]
    public async Task SharedMemorySameProxyShouldReprepareAfterServerRestart()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = budget.Token;
        var name = $"sharplink-shm-int-{Guid.NewGuid():N}";
        await using var original = await SharedMemoryHarness.CreateAsync(name);
        var proxy = original.Proxy;
        var firstGrant = VerifyBehaviorGrant(original.Client, original.Peer);
        Ensure(await proxy.Service.PingAsync(2) == 3, "first prepared session serves");

        await original.DisposeServerOnlyAsync();
        while (original.Client.GetReadinessSnapshot() is not
            { ClusterState: SharpLinkClusterState.Reconnecting, ReadyConnections: 0 })
            await Task.Delay(10, ct);
        var readiness = original.Client.WaitForReadinessAsync(1, ct).AsTask();
        Ensure(!readiness.IsCompleted, "readiness remains pending while the server is down");

        var replacementService = new ConnectionBehaviorService { EndpointId = "replacement" };
        await using var replacement = SharedMemoryHarness.BuildServer(name, replacementService);
        await replacement.StartAsync(ct);
        Ensure((await readiness).ReadyConnections == 1, "one replacement connection restores readiness");
        var peer = ServerRegistryTestAccessor.ActiveConnections((SharpLinkServer)replacement).Values.Single();
        var current = VerifyBehaviorGrant(original.Client, peer);
        Ensure(current.Acknowledgement.Authority.PhysicalSession != firstGrant.Acknowledgement.Authority.PhysicalSession,
            "the replacement has its own physical grant before the first call");
        Ensure(await proxy.Service.PingAsync(3).AsTask().WaitAsync(ct) == 4 &&
               ReferenceEquals(current, VerifyBehaviorGrant(original.Client, peer)),
            "the same proxy uses the replacement session automatically");

        await proxy.PrepareAsync(TimeSpan.FromSeconds(4), ct);
        Ensure(await proxy.Service.GetEndpointIdAsync() == "replacement" &&
               ReferenceEquals(current, VerifyBehaviorGrant(original.Client, peer)),
            "explicit preparation reuses the replacement route");
    }

    private static PreparedContractRoute VerifyBehaviorGrant(ISharpLinkClient client, ServerConnectionState peer)
    {
        Ensure(client.GetVersionConnections().Single().TryGetConnection(out var connection),
            "expected one ready shared-memory connection");
        var contract = typeof(IConnectionBehaviorService);
        Ensure(SharpLinkAssemblyManifestLoader.TryLoad(contract.Assembly, out var manifest).Succeeded,
            "generated connection behavior manifest");
        var id = manifest!.Contracts.Single(entry => entry.ContractType == contract).ContractId;
        Ensure(connection.Session.TryCaptureHandshakeRoute(id, manifest.RpcAssemblyHash, out var route),
            "the connection behavior route is ready at handshake completion");
        var receipt = route.Acknowledgement;
        Ensure(receipt.Authority.PhysicalSession == peer.VersionSessionIdentity &&
               peer.PreparedBindings.TryResolve(receipt.BindingId, out var service) &&
               service.GenerationContractId == id && peer.PreparedBindings.Snapshot(id).Open == 1,
            "one open connection behavior grant belongs to this physical session");
        return route;
    }

    private sealed class SharedMemoryHarness : IAsyncDisposable
    {
        private readonly CancellationTokenSource _serverCts;
        private readonly Task _serverTask;
        private readonly ISharpLinkServer _server;
        private bool _serverDisposed;
        private bool _clientDisposed;

        public ISharpLinkClient Client { get; }
        public ServerConnectionState Peer =>
            ServerRegistryTestAccessor.ActiveConnections((SharpLinkServer)_server).Values.Single();
        public RpcProxy<IConnectionBehaviorService> Proxy { get; }
        public Task PendingCallStarted { get; }

        private SharedMemoryHarness(
            ISharpLinkServer server,
            Task serverTask,
            CancellationTokenSource serverCts,
            ISharpLinkClient client,
            RpcProxy<IConnectionBehaviorService> proxy,
            Task pendingCallStarted)
        {
            _server = server;
            _serverTask = serverTask;
            _serverCts = serverCts;
            Client = client;
            Proxy = proxy;
            PendingCallStarted = pendingCallStarted;
        }

        public static Task<SharedMemoryHarness> CreateAsync()
            => CreateAsync($"sharplink-shm-int-{Guid.NewGuid():N}");

        public static ISharpLinkServer BuildServer(string name, ConnectionBehaviorService service)
            => SharpLinkServerBuilder.Create()
                .UseSharedMemory(name, options =>
                {
                    options.CapacityPerDirectionBytes = 64 * 1024;
                    options.HandshakeTimeout = TimeSpan.FromSeconds(5);
                })

                .UseHeartbeat(TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(500))
                .ReplaceService<IConnectionBehaviorService>(service)
                .Build();

        public static async Task<SharedMemoryHarness> CreateAsync(string name)
        {
            var cts = new CancellationTokenSource();
            var pendingCallStarted = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var server = BuildServer(name, new ConnectionBehaviorService { SlowUnaryStarted = pendingCallStarted });
            var client = SharpLinkClientBuilder.Create().DisableRequestTimeout()
                .UseSharedMemory(name, options =>
                {
                    options.CapacityPerDirectionBytes = 64 * 1024;
                    options.HandshakeTimeout = TimeSpan.FromSeconds(5);
                })

                .UseHeartbeat(TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(500))
                .Build();
            var serverTask = Task.Run(async () =>
            {
                try
                {
                    await server.RunUntilStoppedAsync(cts.Token);
                }
                catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or IOException or SocketException)
                {
                    _ = ex.HResult;
                }
            }, CancellationToken.None);

            try
            {
                await client.ConnectAsync(cts.Token);
                var proxy = client.CreateProxy<IConnectionBehaviorService>();
                await proxy.PrepareAsync(TimeSpan.FromSeconds(4), cts.Token);
                return new SharedMemoryHarness(server, serverTask, cts, client, proxy, pendingCallStarted.Task);
            }
            catch
            {
                try
                {
                    await client.DisposeAsync();
                    await cts.CancelAsync();
                    await server.DisposeAsync();
                    await Task.WhenAny(serverTask, Task.Delay(1000, CancellationToken.None));
                }
                finally
                {
                    cts.Dispose();
                }
                throw;
            }
        }

        public async ValueTask DisposeServerOnlyAsync()
        {
            if (_serverDisposed)
                return;
            _serverDisposed = true;
            try
            {
                await _server.StopAsync(TimeSpan.Zero);
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or ArgumentException)
            {
                _ = ex.HResult;
            }
        }

        public async ValueTask DisposeClientOnlyAsync()
        {
            if (_clientDisposed)
                return;
            _clientDisposed = true;
            try
            {
                await Client.StopAsync();
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or ArgumentException)
            {
                _ = ex.HResult;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await DisposeClientOnlyAsync();
            try
            {
                await _serverCts.CancelAsync();
            }
            catch (ObjectDisposedException)
            {
            }
            await DisposeServerOnlyAsync();
            await Task.WhenAny(_serverTask, Task.Delay(1000, CancellationToken.None));
            _serverCts.Dispose();
        }
    }
}
