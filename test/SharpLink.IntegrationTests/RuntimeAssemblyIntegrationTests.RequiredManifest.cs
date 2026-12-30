using Microsoft.Extensions.DependencyInjection;

namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    [Test, NotInParallel]
    [Arguments(true, false)]
    [Arguments(false, false)]
    [Arguments(true, true)]
    [Arguments(false, true)]
    public async Task BootstrapManifestWithdrawalRejectsOnlyRequiredHandshakeGrants(bool required, bool replace)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        using var plugin = PluginBundle.Load("bootstrap-withdrawal");
        plugin.InvokeServiceStatic("SharpLink.DynamicPlugin.RetiredConnectionService", "ReleaseDispose");
        var type = plugin.GetContractType(PublishedPluginContract);
        Ensure(SharpLinkAssemblyManifestLoader.TryLoad(plugin.ContractAssembly, out var source).Succeeded,
            "generated client declaration");
        var id = source!.Contracts.Single(c => c.ContractType == type).ContractId;
        Ensure(SharpLinkAssemblyManifestLoader.TryLoad(typeof(IShutdownCleanupProbe).Assembly, out var host).Succeeded,
            "generated host declaration");
        await using var provider = new ServiceCollection().AddSingleton(TimeProvider.System).BuildServiceProvider();
        var barrier = new NStudyOutboundProbe(frame => frame.Header.Type == ProtocolV2FrameType.HandshakeResponse);
        var builder = NewNStudyServer(new FixedGeneratedManifestSource([host!]), provider)
            .DisableAutomaticServiceRegistration().UseTransport(new NStudyFenceListener(
                new SocketServerTransportListener(new IPEndPoint(IPAddress.Loopback, 0)), barrier));
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = (SharpLinkServer)builder.Build();
        RegisterSchemaPlugin(server, plugin);
        await server.StartAsync(ct);
        var declaration = required ? nameof(SharpLinkClientBuilder.RequireContract) : nameof(SharpLinkClientBuilder.RegisterContract);
        await using var client = NewNStudyClient(new FixedGeneratedManifestSource([source!]), port, null, dialer =>
            typeof(SharpLinkClientBuilder).GetMethod(declaration)!.MakeGenericMethod(type).Invoke(dialer, null));
        var loader = replace ? new SharedContractServiceLoadContext(plugin.ContractAssembly) : null;
        try
        {
            barrier.StartRecording();
            var connect = client.ConnectAsync(ct).AsTask();
            await barrier.FlushEntered.Task.WaitAsync(ct);
            var peer = ServerRegistryTestAccessor.ActiveConnections(server).Values.Single();
            Ensure(peer.PreparedBindings.Snapshot(id).Open == 1, "the handshake already granted the only declaration");
            if (loader is not null)
            {
                var replacement = loader.LoadFromAssemblyPath(plugin.ServiceAssembly.Location);
                var previous = server.ReadVersionTarget(plugin.ServiceAssembly, id);
                var result = await server.ReplaceAssemblyAsync(plugin.ServiceAssembly, replacement, TimeSpan.Zero, ct);
                Ensure(result.Succeeded && result.ReferencesReleased && server.ReadVersionTarget(replacement, id) != previous &&
                       ServerRegistryTestAccessor.Services(server)[id].RegisteredContractFingerprint == source!.RpcAssemblyHash,
                    "the replacement keeps the same contract ID and assembly fingerprint");
            }
            else
            {
                Ensure((await server.UnregisterAssemblyAsync(plugin.ServiceAssembly, TimeSpan.Zero, ct)).ReferencesReleased &&
                       !ServerRegistryTestAccessor.Services(server).ContainsKey(id), "the service disappeared");
            }
            Ensure(peer.PreparedBindings.Snapshot(id).Open == 0, "the original grant closed before the initial manifest");
            barrier.Release();
            try
            {
                await connect.WaitAsync(ct);
                Ensure(!required && client.GetReadinessSnapshot().ReadyConnections == 1,
                    "only an optional declaration can become ready after withdrawal");
                var session = NStudyClientSession(client);
                await WaitForNStudyAsync(() => session.PreparedBindingCount == 0, ct);
            }
            catch (SharpLinkException error) when (required && error.Code == SharpLinkErrorCode.FailedPrecondition)
            {
                Ensure(client.GetReadinessSnapshot().ReadyConnections == 0 && peer.BootstrapManifestGeneration < 0,
                    "the listener rejects the retired grant before publishing the initial manifest");
            }
        }
        finally
        {
            barrier.Release();
            loader?.Unload();
        }
    }
}
