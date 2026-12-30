using System.Reflection;
using Microsoft.Extensions.DependencyInjection;

namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    [Test, NotInParallel]
    public async Task OversizedGenerationRetiresWithoutSendingAnOvertakenManifestAfterGoAway()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        using var plugin = PluginBundle.Load("manifest-overtaken");
        await using var provider = new ServiceCollection().AddSingleton(TimeProvider.System).BuildServiceProvider();
        var tail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = new NStudyOutboundProbe(frame => frame.Header.Type == ProtocolV2FrameType.Response);
        var builder = SharpLinkServerBuilder.Create().UseServiceProvider(provider)
            .DisableAutomaticServiceRegistration()
            .AddService<IConnectionBehaviorService>(new ConnectionBehaviorService { ContinueSlowRange = tail.Task })
            .UseTransport(new NStudyFenceListener(
                new SocketServerTransportListener(new IPEndPoint(IPAddress.Loopback, 0)), probe, firstOnly: true))
            .UseRuntime(runtime => runtime.PerformanceProfile = SharpLinkPerformanceProfile.LowLatency);
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = (SharpLinkServer)builder.Build();
        await using var client = (SharpLinkClient)SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port)
            .DisableRequestTimeout().DisableImplicitContractBinding()
            .UseProtocol(options => options.MaxFramePayloadBytes = 1024).Build();
        await server.StartAsync(ct);
        var original = ServerRegistryTestAccessor.Services(server);
        try
        {
            PadManifest(server, 41);
            await client.ConnectAsync(ct);
        }
        finally { ServerRegistryTestAccessor.PublishServices(server, original); }

        var sender = NStudyServerConnection(server).Session;
        var receiver = NStudyClientSession(client);
        var proxy = client.GetProxy<IConnectionBehaviorService>();
        await using var stream = proxy.SlowRangeAsync(2, 0, ct).GetAsyncEnumerator(ct);
        try
        {
            Ensure(await stream.MoveNextAsync() && stream.Current == 0, "admit a stream before retirement");
            await sender.FlushSendQueueAsync(ct);
            probe.StartRecording();
            var ping = proxy.PingAsync(41).AsTask();
            await probe.FlushEntered.Task.WaitAsync(ct);
            var responseBytes = sender.QueuedSendBytes;
            Ensure(responseBytes is > 0 and < 1024, "a small unary response pins the physical flush");

            // Register separately to prevent the publication worker coalescing the
            // two generations. The first full snapshot must already own queue bytes.
            await PublishAsync(plugin.ContractAssembly, 42,
                () => sender.QueuedSendBytes >= responseBytes + 1024);
            var withManifest = sender.QueuedSendBytes;
            await PublishAsync(plugin.ServiceAssembly, 43,
                () => sender.IsDraining && sender.QueuedSendBytes > withManifest);

            probe.Release();
            Ensure(await ping.WaitAsync(ct) == 42, "the blocked response remains deliverable");
            await WaitForNStudyAsync(() => receiver.IsDraining && sender.QueuedSendBytes == 0, ct);
            var frames = probe.Flushed.Select(frame => frame.Header.Type).ToArray();
            Ensure(frames.Contains(ProtocolV2FrameType.GoAway) &&
                   !frames.Contains(ProtocolV2FrameType.ContractManifest),
                "the queued ordinary snapshot was superseded by GoAway");
            tail.TrySetResult();
            Ensure(await stream.MoveNextAsync() && stream.Current == 1 && !await stream.MoveNextAsync(),
                "the accepted stream receives its remaining data and EOF");
        }
        finally
        {
            probe.Release();
            tail.TrySetResult();
        }

        async Task PublishAsync(Assembly assembly, int contracts, Func<bool> queued)
        {
            var selected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            server.ContractManifestPublishBarrierForTesting = () =>
            {
                selected.TrySetResult();
                return release.Task;
            };
            try
            {
                Ensure(server.RegisterAssembly(assembly).Succeeded, "register a new dynamic generation");
                await selected.Task.WaitAsync(ct);
                var saved = ServerRegistryTestAccessor.Services(server);
                try
                {
                    PadManifest(server, contracts);
                    release.TrySetResult();
                    await WaitForNStudyAsync(queued, ct);
                }
                finally { ServerRegistryTestAccessor.PublishServices(server, saved); }
            }
            finally
            {
                server.ContractManifestPublishBarrierForTesting = null;
                release.TrySetResult();
            }
        }
    }
}
