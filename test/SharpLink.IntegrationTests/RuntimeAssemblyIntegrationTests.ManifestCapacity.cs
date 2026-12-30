using System.Collections.Frozen;
using Microsoft.Extensions.DependencyInjection;

namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    [Test, NotInParallel]
    [Arguments(1024, 65536, 42, true)]
    [Arguments(1024, 65536, 43, false)]
    [Arguments(65536, 32768, 1022, true)]
    [Arguments(65536, 32768, 1023, false)]
    [Arguments(65536, 16384, 1023, true)]
    public async Task BootstrapManifestHonorsBothNegotiatedFrameAndNormalQueue(
        int frame, int queue, int contracts, bool fits)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var builder = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .DisableAutomaticServiceRegistration().EnableService<IConnectionBehaviorService>()
            .UseRuntime(runtime => runtime.FlowControl.MaxSendQueueBytes = queue);
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = (SharpLinkServer)builder.Build();
        await using var client = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port)
            .DisableRequestTimeout().DisableImplicitContractBinding()
            .UseProtocol(protocol => protocol.MaxFramePayloadBytes = frame).Build();
        await server.StartAsync(ct);
        var original = ServerRegistryTestAccessor.Services(server);
        try
        {
            PadManifest(server, contracts);
            try
            {
                await client.ConnectAsync(ct);
                Ensure(fits && await client.GetProxy<IConnectionBehaviorService>().PingAsync(41) == 42,
                    "the complete boundary-sized manifest enables a real call");
            }
            catch (SharpLinkException failure) when (!fits && failure.Code == SharpLinkErrorCode.ResourceExhausted)
            {
                Ensure(failure.Message.Contains("manifest", StringComparison.OrdinalIgnoreCase) &&
                       client.GetReadinessSnapshot().ReadyConnections == 0,
                    "an unrepresentable manifest fails negotiation explicitly");
            }
        }
        finally { ServerRegistryTestAccessor.PublishServices(server, original); }
    }

    [Test, NotInParallel]
    public async Task ManifestGrowingAfterHandshakeAcceptanceMustRejectBeforeReadiness()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var barrier = new NStudyOutboundProbe(frame => frame.Header.Type == ProtocolV2FrameType.HandshakeResponse);
        var builder = SharpLinkServerBuilder.Create().DisableAutomaticServiceRegistration()
            .EnableService<IConnectionBehaviorService>().UseTransport(new NStudyFenceListener(
                new SocketServerTransportListener(new IPEndPoint(IPAddress.Loopback, 0)), barrier));
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = (SharpLinkServer)builder.Build();
        await using var client = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port)
            .UseRequestTimeout().RequireContract<IConnectionBehaviorService>()
            .UseProtocol(options => options.MaxFramePayloadBytes = 1024).Build();
        await server.StartAsync(ct);
        var original = ServerRegistryTestAccessor.Services(server);
        try
        {
            PadManifest(server, 42);
            barrier.StartRecording();
            var connect = client.ConnectAsync(ct).AsTask();
            await barrier.FlushEntered.Task.WaitAsync(ct);
            PadManifest(server, 43);
            barrier.Release();
            try
            {
                await connect.WaitAsync(ct);
                throw new InvalidOperationException("A connection without its bootstrap manifest became Ready.");
            }
            catch (SharpLinkException failure) when (failure.Code == SharpLinkErrorCode.ResourceExhausted)
            {
                Ensure(failure.Message.Contains("manifest", StringComparison.OrdinalIgnoreCase) &&
                       client.GetReadinessSnapshot().ReadyConnections == 0,
                    "a post-acceptance GoAway preserves the manifest failure");
            }
        }
        finally
        {
            barrier.Release();
            ServerRegistryTestAccessor.PublishServices(server, original);
        }
    }

    [Test, NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ManifestPublicationIsolatesAnUndersizedOrBackpressuredPeer(bool transient)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        using var plugin = PluginBundle.Load("manifest-isolation");
        await using var provider = new ServiceCollection().AddSingleton(TimeProvider.System).BuildServiceProvider();
        var responses = new NStudyOutboundProbe(frame => transient && frame.Header.Type == ProtocolV2FrameType.Response);
        var builder = SharpLinkServerBuilder.Create().UseServiceProvider(provider)
            .DisableAutomaticServiceRegistration().EnableService<ICompressionService>()
            .UseTransport(new NStudyFenceListener(new SocketServerTransportListener(
                new IPEndPoint(IPAddress.Loopback, 0)), responses))
            .UseRuntime(runtime => runtime.FlowControl.MaxSendQueueBytes = 32768);
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = (SharpLinkServer)builder.Build();
        await using var constrained = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port)
            .DisableRequestTimeout().DisableImplicitContractBinding()
            .UseProtocol(options => options.MaxFramePayloadBytes = transient ? 65536 : 1024).Build();
        await using var healthy = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port)
            .DisableRequestTimeout().DisableImplicitContractBinding().Build();
        await server.StartAsync(ct);
        var original = ServerRegistryTestAccessor.Services(server);
        try
        {
            PadManifest(server, 42);
            await constrained.ConnectAsync(ct);
            await healthy.ConnectAsync(ct);
        }
        finally { ServerRegistryTestAccessor.PublishServices(server, original); }

        var prior = NStudyClientSession((SharpLinkClient)constrained);
        var survivor = NStudyClientSession((SharpLinkClient)healthy);
        var receiver = CreateLocal(healthy);
        var stalled = CreateLocal(constrained);
        var ready = healthy.WaitForContractsReadyAsync([plugin.ContractType], TimeSpan.FromSeconds(8), ct).AsTask();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var selected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.ContractManifestPublishBarrierForTesting = () =>
        {
            selected.TrySetResult();
            return release.Task;
        };
        FrozenDictionary<long, ServiceRegistration>? saved = null;
        try
        {
            responses.StartRecording();
            Task<byte[]>? pending = null;
            if (transient)
            {
                pending = constrained.GetProxy<ICompressionService>().EchoBytesAsync(new byte[25000]).AsTask();
                await responses.FlushEntered.Task.WaitAsync(ct);
                Ensure(ServerRegistryTestAccessor.ActiveConnections(server).Values.Any(
                    connection => connection.Session.QueuedSendBytes > 24576),
                    "a real unary response occupies the normal queue budget");
            }
            Ensure(server.RegisterAssembly(plugin.ContractAssembly).Succeeded &&
                   server.RegisterAssembly(plugin.ServiceAssembly).Succeeded, "publish a real dynamic service");
            await selected.Task.WaitAsync(ct);
            saved = ServerRegistryTestAccessor.Services(server);
            PadManifest(server, Math.Max(43, saved.Count));
            release.TrySetResult();

            await ready.WaitAsync(ct);
            Ensure(ReferenceEquals(survivor, NStudyClientSession((SharpLinkClient)healthy)) &&
                   await InvokeValueTaskAsync<int>(receiver.Service, plugin.ContractType, "UnaryAsync", 41, ct) == 42,
                "the healthy connection sees the new generation without reconnect or another registry change");
            if (pending is not null)
            {
                responses.Release();
                Ensure((await pending.WaitAsync(ct)).Length == 25000, "the delayed response is delivered");
                await constrained.WaitForContractsReadyAsync([plugin.ContractType], TimeSpan.FromSeconds(5), ct);
                Ensure(ReferenceEquals(prior, NStudyClientSession((SharpLinkClient)constrained)) &&
                       await InvokeValueTaskAsync<int>(stalled.Service, plugin.ContractType, "UnaryAsync", 41, ct) == 42,
                    "the same generation reaches the backpressured connection once capacity returns");
            }
            else
            {
                await WaitForNStudyAsync(() => !prior.IsConnected &&
                    responses.Flushed.Any(frame => frame.Header.Type == ProtocolV2FrameType.GoAway), ct);
            }
        }
        finally
        {
            responses.Release();
            release.TrySetResult();
            server.ContractManifestPublishBarrierForTesting = null;
            if (saved is not null)
                ServerRegistryTestAccessor.PublishServices(server, saved);
        }

        PreparedGeneratedProxy CreateLocal(ISharpLinkClient client)
        {
            Ensure(client.RegisterAssembly(plugin.ContractAssembly).Succeeded, "register the local plugin");
            return CreatePreparedGeneratedProxy(client, plugin.ContractType);
        }
    }

    // Give a real static service additional advertised IDs to hit the exact wire
    // boundary without generating a thousand throwaway contracts. Never call an alias.
    private static void PadManifest(SharpLinkServer server, int count)
    {
        var current = ServerRegistryTestAccessor.Services(server);
        var entries = new Dictionary<long, ServiceRegistration>(current);
        var service = current.Values.First(entry => entry.Module is null);
        for (var key = long.MaxValue; entries.Count < count; key--)
            entries.TryAdd(key, service);
        Ensure(entries.Count == count, "expected registry size at the frame boundary");
        ServerRegistryTestAccessor.PublishServices(server, entries.ToFrozenDictionary());
    }
}
