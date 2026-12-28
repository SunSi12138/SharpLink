using System.Collections.Frozen;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;

namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    private const int InventoryBoundaryCount = 596;
    private const int InventoryBoundaryPayload = 80 + InventoryBoundaryCount * 48;
    // Inventory frames share the normal lane, leaving one reserve each for unary replies and controls.
    private const int InventoryBoundaryQueue = InventoryBoundaryPayload + ProtocolV3Constants.HeaderBytes + 2 * 4096;

    [Test]
    [NotInParallel]
    [Arguments(32 * 1024, 64 * 1024, false)]
    [Arguments(32_799, 64 * 1024, false)]
    [Arguments(InventoryBoundaryQueue - 1, 64 * 1024, false)]
    [Arguments(InventoryBoundaryQueue, 64 * 1024, true)]
    [Arguments(64 * 1024, InventoryBoundaryPayload - 1, false)]
    [Arguments(64 * 1024, InventoryBoundaryPayload, true)]
    // Below the reserve threshold an empty queue admits one oversized frame.
    [Arguments(16 * 1024, InventoryBoundaryPayload, true)]
    public async Task VersionInventoryRepliesRespectQueueAndNegotiatedLimitsInBothDirections(
        int queueBytes, int payloadBytes, bool fits)
    {
        const int count = InventoryBoundaryCount;
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        Ensure(SharpLinkAssemblyManifestLoader.TryLoad(typeof(IShutdownCleanupProbe).Assembly, out var manifest).Succeeded,
            "load the generated probe manifest");
        var source = new FixedGeneratedManifestSource([manifest!]);
        await using var provider = new ServiceCollection().AddSingleton(TimeProvider.System).BuildServiceProvider();
        var builder = NewNStudyServer(source, provider)
            .UseProtocol(options => options.MaxFramePayloadBytes = payloadBytes)
            .UseRuntime(options => options.FlowControl.MaxSendQueueBytes = queueBytes)
            .UseTcp(0, IPAddress.Loopback);
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = (SharpLinkServer)builder.Build();
        await using var client = NewNStudyClient(source, port, null,
            b => b.UseRuntime(options => options.FlowControl.MaxSendQueueBytes = queueBytes));
        await server.StartAsync(ct);
        await client.ConnectAsync(ct);
        var probe = client.CreateProxy<IShutdownCleanupProbe>();
        await probe.PrepareAsync(TimeSpan.FromSeconds(5), ct);
        var peer = server.GetVersionPeers().Single();

        // Expand only the published snapshots after the handshake to isolate inventory replies.
        var services = ServerRegistryTestAccessor.Services(server);
        var service = services.Values.First(s => s.ContractType == typeof(IShutdownCleanupProbe));
        var lookup = (ClientProxyLookup)typeof(SharpLinkClient).GetField("_proxies",
            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(client)!;
        var proxies = lookup.Capture();
        var proxy = proxies[typeof(IShutdownCleanupProbe)];
        try
        {
            ServerRegistryTestAccessor.PublishServices(server,
                Enumerable.Range(1, count).ToFrozenDictionary(id => (long)id, _ => service));
            lookup.Publish(typeof(object).Assembly.ExportedTypes.Take(count)
                .Select((type, index) => new SharpLinkClient.ClientProxyRegistration(
                    proxy.Descriptor with { ContractType = type, ContractId = index + 1 },
                    null, proxy.Codecs, proxy.AssemblyFingerprint))
                .ToFrozenDictionary(p => p.Descriptor.ContractType));
            Ensure(server.GetLocalVersionInventory().Registrations.Count == count &&
                   client.GetLocalVersionInventory().Registrations.Count == count, "local inventories remain complete");
            await CheckReplyAsync(client.QueryPeerVersionInventoryAsync(ct));
            await CheckReplyAsync(server.QueryPeerVersionInventoryAsync(peer, ct));
        }
        finally
        {
            lookup.Publish(proxies);
            ServerRegistryTestAccessor.PublishServices(server, services);
        }

        Ensure((await client.QueryPeerVersionInventoryAsync(ct)).Session == peer &&
               (await server.QueryPeerVersionInventoryAsync(peer, ct)).Session == peer &&
               await probe.Service.TouchAsync(7, ct) == 107,
            "both read loops and the prepared RPC survive on the same physical session");

        async Task CheckReplyAsync(ValueTask<SharpLinkVersionInventory> query)
        {
            try
            {
                var reply = await query;
                Ensure(fits && reply.Session == peer && reply.Registrations.Count == count,
                    "an inventory must fit in full or report resource exhaustion");
            }
            catch (SharpLinkException error) when (!fits && error.Code == SharpLinkErrorCode.ResourceExhausted) { }
        }
    }
}
