using SharpLink.Client;
using SharpLink.UnitTests.Runtime;
using static SharpLink.UnitTests.Client.SharpLinkClientLifecycleReadinessDrainSupport;
using static SharpLink.UnitTests.Client.SharpLinkClientLifecycleSharedSupport;

namespace SharpLink.UnitTests.Client;

public sealed class RemoteGoAwayVersionTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RemoteGoAwaySuppressesLateControlRepliesEvenAfterLocalRetirement(bool retiredLocally)
    {
        var guard = TimeSpan.FromSeconds(4);
        var transport = new TestClientTransportFactory(ProtocolV2Capabilities.DotNetExtensions |
            ContractBindingWire.CoordinationCapability | ContractBindingWire.OfferAdmissionCapability);
        var wire = transport.Connection;
        await using var client = ClientBuilderTestHelper.Build(transport,
            builder => builder.UseTimeProvider(new ManualTimeProvider()));
        client.VersionCoordinationMode = VersionCoordinationPolicy.Automatic;
        await client.ConnectAsync();
        var connection = GetOnlyReadyConnection(client);
        await wire.WaitForSentPacket(ProtocolV2FrameType.Ping).WaitAsync(guard);
        var result = connection.PendingCalls.Rent<int>(out var requestId).AsValueTask().AsTask();
        if (retiredLocally)
            Ensure(connection.MarkDraining(), "The peer must start in local drain.");
        await InjectGoAwayAsync(wire);

        // Older listeners can prioritize GoAway over these application-lane
        // frames but will reject a control receipt after their own drain cut.
        var authority = new VersionSessionAuthority(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var query = new ArrayBufferWriter<byte>();
        ContractBindingWire.WriteInventoryQueryAuthority(query, authority);
        await wire.InjectFrameAsync(ContractBindingWire.InventoryQuery, ProtocolV2FrameFlags.None, 1, query.WrittenMemory);
        var change = new VersionCoordinationChange(2, WireVersionInitiator.Client, authority, 42, new(1, 2),
            new(Guid.NewGuid(), 1), new(Guid.NewGuid(), 2));
        var offer = new ArrayBufferWriter<byte>();
        ContractBindingWire.WriteCoordination(offer, new(VersionCoordinationPhase.Offer, change));
        await wire.InjectFrameAsync(ContractBindingWire.Coordination, ProtocolV2FrameFlags.None, change.Id, offer.WrittenMemory);
        await wire.InjectFrameAsync(ProtocolV2FrameType.Ping, ProtocolV2FrameFlags.None, 0, new byte[sizeof(long)]);

        // Both control handlers settle before this reader can answer the Ping.
        var next = await wire.TryReadNextSentFrameAsync(guard);
        Ensure(next is { Header.Type: ProtocolV2FrameType.Pong } && connection.Session.IsConnected &&
            connection.Session.ProtocolPhase == RpcSessionProtocolPhase.Draining,
            "A late control reply would cause the old listener to disconnect.");
        await wire.InjectInt32ResponseAsync(requestId, 42);
        Ensure(await result.WaitAsync(guard) == 42, "The previously accepted call must finish on this session.");
    }
}
