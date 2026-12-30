using System.IO.Pipelines;

namespace SharpLink.UnitTests.Runtime;

public partial class RpcSessionLifecycleTests
{
    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task DrainAllowsOnlyNegotiatedControlDirections(bool server, bool optional)
    {
        var input = new Pipe();
        var output = new Pipe();
        await using var session = RpcSessionTestFixture.CreateSessionOverTestTransport(
            "drain-control-directions", input.Reader, output.Writer,
            server ? RpcSessionTestFixture.ServerOptions() : RpcSessionTestFixture.ClientOptions(),
            completeHandshake: false);
        var capabilities = optional
            ? ProtocolV2Capabilities.HealthCheck | ProtocolV2Capabilities.ContractManifest |
              ContractBindingWire.CoordinationCapability | ContractBindingWire.TargetDeclarationCapability
            : ProtocolV2Capabilities.None;

        void Check(ProtocolV2FrameType type, bool accepted)
        {
            var error = CaptureException(() => session.EnsureInboundFrameAllowed(type));
            Ensure(accepted ? error is null : error is SharpLinkException { Code: SharpLinkErrorCode.ProtocolViolation },
                $"Unexpected inbound {type} in {session.ProtocolPhase} for {session.Role} ({capabilities}): {error}");
        }

        Check(ContractBindingWire.Bind, false);
        Check(ContractBindingWire.BindAck, false);
        RpcSessionTestFixture.CompleteHandshake(session, capabilities);
        session.MarkDraining();
        session.MarkDraining();
        Ensure(session.IsDraining, "repeated drains preserve the original boundary");
        Check(ContractBindingWire.Bind, server);
        Check(ContractBindingWire.BindAck, !server);
        Check(ContractBindingWire.Release, server);
        Check(ContractBindingWire.InventoryQuery, true);
        Check(ContractBindingWire.InventoryReply, true);
        Check(ContractBindingWire.Coordination, optional);
        Check(ContractBindingWire.TargetDeclaration, server && optional);
        Check(ContractBindingWire.TargetDeclarationReply, !server && optional);
        Check(ProtocolV2FrameType.HealthCheck, server && optional);
        Check(ProtocolV2FrameType.ContractManifest, !server && optional);
        Check(ProtocolV2FrameType.Request, false);
        Check(ContractBindingWire.OneWayInputRequest, false);
        Check(ProtocolV2FrameType.HandshakeRequest, false);
        Check(ProtocolV2FrameType.HandshakeResponse, false);
        Check((ProtocolV2FrameType)255, false);
        await input.Writer.CompleteAsync();
        await output.Reader.CompleteAsync();
    }
}
