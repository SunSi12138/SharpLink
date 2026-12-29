using System.IO.Pipelines;

namespace SharpLink.UnitTests.Runtime;

public sealed class ServerControlReplyTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GoAwayFollowsTheRegisteredBindReplyAcrossDrain(bool alreadyDraining)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ct = guard.Token;
        var output = new Pipe();
        await using var session = RpcSessionTestFixture.CreateSessionOverTestTransport(
            "server-bind-drain", new Pipe().Reader, output.Writer, RpcSessionTestFixture.ServerOptions());
        if (alreadyDraining)
            session.MarkDraining();
        Ensure(session.TryBeginServerControlReply(ContractBindingWire.BindAck), "register one binding reply");
        // If the first lifecycle owner has yet to reach Session.MarkDraining,
        // the concurrent GoAway caller must complete that transition itself.
        var goAway = session.SendGoAwayAsync(0, SharpLinkErrorCode.Unavailable, "draining", ct).AsTask();
        try
        {
            Ensure(session.ProtocolPhase == RpcSessionProtocolPhase.Draining, "seal only a draining session");
            Ensure(!goAway.IsCompleted && !session.TryBeginServerControlReply(ContractBindingWire.InventoryReply),
                "GoAway seals new replies and waits for the previous writer");
            var ack = new ContractBindAck(ContractBindStatus.Unavailable, 41, new RpcHash128(1, 2),
                new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()), 0, default);
            await session.SendContractBindAckAsync(7, ack, ct);
            Ensure(!goAway.IsCompleted, "the registered writer owns the fence until it observes its flush");
        }
        finally
        {
            session.EndServerControlReply(ContractBindingWire.BindAck);
        }

        await goAway.WaitAsync(ct);
        var result = await output.Reader.ReadAsync(ct);
        var bytes = result.Buffer;
        try
        {
            Ensure(ProtocolV2FrameParser.TryReadFrame(ref bytes, session.RuntimeContext.Protocol,
                    out var header, out var payload) && header.Type == ContractBindingWire.BindAck &&
                   header.RequestId == 7 && ContractBindingWire.ReadAck(payload).Status == ContractBindStatus.Unavailable,
                "the original operation receives its refusal before GoAway");
            Ensure(ProtocolV2FrameParser.TryReadFrame(ref bytes, session.RuntimeContext.Protocol,
                    out header, out _) && header.Type == ProtocolV2FrameType.GoAway && bytes.IsEmpty,
                "only GoAway follows the refusal");
        }
        finally
        {
            output.Reader.AdvanceTo(result.Buffer.End);
        }
        Ensure(!session.TryBeginServerControlReply(ContractBindingWire.BindAck), "no late acknowledgements");
    }

    [Test]
    public async Task CancellingAControlDrainWaiterCannotReopenOrReleaseAnotherReply()
    {
        await using var session = RpcSessionTestFixture.CreateSessionOverTestTransport(
            "reply-cancellation", new Pipe().Reader, new Pipe().Writer, RpcSessionTestFixture.ServerOptions());
        Ensure(session.TryBeginServerControlReply(ContractBindingWire.BindAck) &&
               session.TryBeginServerControlReply(ContractBindingWire.InventoryReply), "register both replies");
        session.MarkDraining();
        using var cancelled = new CancellationTokenSource();
        var first = session.SealServerControlRepliesAsync(cancelled.Token);
        var second = session.SealServerControlRepliesAsync(default);
        cancelled.Cancel();
        try
        {
            await first.WaitAsync(TimeSpan.FromSeconds(5));
            throw new InvalidOperationException("The cancelled waiter unexpectedly completed.");
        }
        catch (OperationCanceledException) when (cancelled.IsCancellationRequested) { }
        session.EndServerControlReply(ContractBindingWire.BindAck);
        Ensure(!second.IsCompleted && !session.TryBeginServerControlReply(ContractBindingWire.BindAck),
            "the inventory reply still owns the sealed gate");
        session.EndServerControlReply(ContractBindingWire.InventoryReply);
        await second.WaitAsync(TimeSpan.FromSeconds(5));
        Ensure(session.SealServerControlRepliesAsync(default).IsCompletedSuccessfully, "the gate remains drained");
    }

    [Test]
    public async Task ServerReplyRegistrationRequiresRoleHandshakeAndNegotiatedCapability()
    {
        await using var server = RpcSessionTestFixture.CreateSessionOverTestTransport(
            "server-reply-role", new Pipe().Reader, new Pipe().Writer, RpcSessionTestFixture.ServerOptions(),
            completeHandshake: false);
        await using var client = RpcSessionTestFixture.CreateSessionOverTestTransport(
            "client-reply-role", new Pipe().Reader, new Pipe().Writer, RpcSessionTestFixture.ClientOptions());
        MustReject(server, ContractBindingWire.BindAck);
        RpcSessionTestFixture.CompleteHandshake(server);
        server.MarkDraining();
        client.MarkDraining();
        MustReject(client, ContractBindingWire.BindAck);
        MustReject(server, ContractBindingWire.TargetDeclarationReply);
        MustReject(server, ContractBindingWire.Bind);
        MustReject(server, ContractBindingWire.Release);
        Ensure(server.SealServerControlRepliesAsync(default).IsCompletedSuccessfully, "no invalid reply owns the drain");

        static void MustReject(RpcSession session, ProtocolV2FrameType type)
        {
            try { session.TryBeginServerControlReply(type); }
            catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.ProtocolViolation) { return; }
            throw new InvalidOperationException($"Accepted invalid server control reply {type}.");
        }
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
