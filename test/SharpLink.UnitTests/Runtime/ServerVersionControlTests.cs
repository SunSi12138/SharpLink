using System.IO.Pipelines;

namespace SharpLink.UnitTests.Runtime;

public sealed class ServerVersionControlTests
{
    private const ProtocolV2Capabilities Controls =
        ContractBindingWire.CoordinationCapability | ContractBindingWire.OfferAdmissionCapability;
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(5);
    private static readonly VersionSessionAuthority Authority = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
    private static readonly VersionCoordinationChange Change = new(7, WireVersionInitiator.Server, Authority,
        42, new(1, 2), new(Guid.NewGuid(), 1), new(Guid.NewGuid(), 2));

    [Test]
    [Arguments("query", false)]
    [Arguments("query", true)]
    [Arguments("offer", false)]
    [Arguments("offer", true)]
    [Arguments("activate", false)]
    [Arguments("activate", true)]
    public async Task GoAwayCannotOvertakeAnUnselectedServerVersionFrame(string kind, bool cancelCaller)
    {
        using var guard = new CancellationTokenSource(Guard);
        using var caller = new CancellationTokenSource();
        var ct = guard.Token;
        var output = new Pipe(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1,
            useSynchronizationContext: false));
        await using var session = RpcSessionTestFixture.CreateSessionOverTestTransport("version-order",
            new Pipe().Reader, output.Writer, RpcSessionTestFixture.ServerOptions(), completeHandshake: false);
        RpcSessionTestFixture.CompleteHandshake(session, Controls);
        try
        {
            // The pump cannot select another lane until this first flush completes.
            await session.SendPongWithBackpressureAsync(1, ct);
            var first = await output.Reader.ReadAsync(ct);
            var held = session.QueuedSendBytes;
            var activate = kind == "activate";
            if (activate)
                session.BlockVersionTargetBinding(Change);
            var phase = activate ? VersionCoordinationPhase.Activated : VersionCoordinationPhase.Offer;
            Task operation = kind == "query"
                ? session.QueryClientVersionInventoryCoreAsync(Authority, caller.Token)
                : session.SendVersionCoordinationAsync(new(phase, Change), caller.Token).AsTask();
            var queued = session.QueuedSendBytes;
            Ensure(queued > held && !operation.IsCompleted && (!activate || session.MayBindVersionTarget(Change.Target)));
            if (cancelCaller)
            {
                caller.Cancel();
                try { await operation.WaitAsync(ct); throw new InvalidOperationException("Expected caller cancellation."); }
                catch (OperationCanceledException) when (caller.IsCancellationRequested && !ct.IsCancellationRequested) { }
            }
            session.MarkDraining();
            var close = session.SendGoAwayAsync(0, SharpLinkErrorCode.Unavailable, "draining", ct).AsTask();
            Ensure(!close.IsCompleted && session.QueuedSendBytes == queued);
            output.Reader.AdvanceTo(first.Buffer.End);

            var next = await output.Reader.ReadAsync(ct);
            var bytes = next.Buffer;
            Ensure(ProtocolV2FrameParser.TryReadFrame(ref bytes, session.RuntimeContext.Protocol, out var header,
                out var payload) && bytes.IsEmpty);
            if (kind == "query")
                Ensure(header.Type == ContractBindingWire.InventoryQuery &&
                    ContractBindingWire.ReadInventoryQueryAuthority(payload) == Authority);
            else
                Ensure(header.Type == ContractBindingWire.Coordination &&
                    ContractBindingWire.ReadCoordination(header.RequestId, payload) == new VersionCoordinationMessage(phase, Change));
            Ensure(!close.IsCompleted);
            output.Reader.AdvanceTo(next.Buffer.End);
            var last = await output.Reader.ReadAsync(ct);
            bytes = last.Buffer;
            Ensure(ProtocolV2FrameParser.TryReadFrame(ref bytes, session.RuntimeContext.Protocol, out header, out _) &&
                header.Type == ProtocolV2FrameType.GoAway && bytes.IsEmpty);
            output.Reader.AdvanceTo(last.Buffer.End);
            await close.WaitAsync(ct);
            if (!cancelCaller)
            {
                if (kind == "query")
                    await Unavailable(operation);
                else
                    await operation.WaitAsync(ct);
            }
            Ensure(session.IsConnected);
        }
        finally { await output.Reader.CompleteAsync(); }
    }

    [Test]
    [Arguments("enrolled")]
    [Arguments("candidate")]
    [Arguments("proposal")]
    [Arguments("late-proposal")]
    [Arguments("ready")]
    public async Task ServerSettlesTheExactWaitingPeerBeforeTheGoAwaySeal(string cut)
    {
        var transport = new TestTransportConnection();
        await using var session = new RpcSession(transport, RpcSessionTestFixture.ServerOptions());
        RpcSessionTestFixture.CompleteHandshake(session, Controls);
        var change = Change with { Initiator = cut == "candidate" ? WireVersionInitiator.Server : WireVersionInitiator.Client };
        await Send(VersionCoordinationPhase.Offer);
        Receive(new(VersionCoordinationPhase.Enrolled, change));
        if (cut != "enrolled")
            await Send(VersionCoordinationPhase.Candidate);
        if (cut is "proposal" or "ready")
            Receive(new(VersionCoordinationPhase.Propose, change));
        if (cut == "ready")
        {
            await Send(VersionCoordinationPhase.Prepare);
            Receive(new(VersionCoordinationPhase.Ready, change, Guid.NewGuid()));
        }
        session.MarkDraining();
        if (cut == "late-proposal")
            Receive(new(VersionCoordinationPhase.Propose, change));
        session.MarkDraining();
        if (cut == "candidate")
            Ensure(await Read() == new VersionCoordinationMessage(VersionCoordinationPhase.Propose, change));
        Ensure(await Read() == new VersionCoordinationMessage(VersionCoordinationPhase.Declined, change,
            DeclineReason: WireVersionDeclineReason.CandidateChanged));
        await session.SendGoAwayAsync(0, SharpLinkErrorCode.Unavailable, "draining").AsTask().WaitAsync(Guard);
        Ensure((await transport.TryReadNextSentFrameAsync(Guard))?.Header.Type == ProtocolV2FrameType.GoAway);
        Ensure(session.IsConnected);

        async Task Send(VersionCoordinationPhase phase)
        {
            await session.SendVersionCoordinationAsync(new(phase, change), default).AsTask().WaitAsync(Guard);
            Ensure(await Read() == new VersionCoordinationMessage(phase, change));
        }

        void Receive(VersionCoordinationMessage message)
        {
            var encoded = new ArrayBufferWriter<byte>();
            ContractBindingWire.WriteCoordination(encoded, message);
            Ensure(session.OnVersionCoordination(change.Id, new(encoded.WrittenMemory)) is null);
        }

        async Task<VersionCoordinationMessage> Read()
        {
            var frame = await transport.TryReadNextSentFrameAsync(Guard)
                ?? throw new InvalidOperationException("No version receipt before the deadline.");
            Ensure(frame.Header.Type == ContractBindingWire.Coordination);
            return ContractBindingWire.ReadCoordination(frame.Header.RequestId, new(frame.Payload));
        }
    }

    [Test]
    [Arguments("candidate")]
    [Arguments("cancelled-candidate")]
    [Arguments("propose")]
    [Arguments("cancelled-propose")]
    [Arguments("late-enrolled")]
    [Arguments("client-proposal")]
    [Arguments("late-client-proposal")]
    [Arguments("ready")]
    [Arguments("late-ready")]
    [Arguments("awaiting-proposal")]
    [Arguments("awaiting-ready")]
    public async Task DrainingDuringAControlFlushSettlesTheLastConfirmedPhaseBeforeGoAway(string cut)
    {
        using var guard = new CancellationTokenSource(Guard);
        using var caller = new CancellationTokenSource();
        var ct = guard.Token;
        var output = new Pipe(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1,
            useSynchronizationContext: false));
        await using var session = RpcSessionTestFixture.CreateSessionOverTestTransport("version-handoff",
            new Pipe().Reader, output.Writer, RpcSessionTestFixture.ServerOptions(), completeHandshake: false);
        RpcSessionTestFixture.CompleteHandshake(session, Controls);
        var change = cut is "candidate" or "cancelled-candidate" or "propose" or "cancelled-propose"
            ? Change : Change with { Initiator = WireVersionInitiator.Client };
        var phase = cut switch
        {
            "late-enrolled" => VersionCoordinationPhase.Offer,
            "propose" or "cancelled-propose" => VersionCoordinationPhase.Propose,
            "ready" or "late-ready" or "awaiting-ready" => VersionCoordinationPhase.Prepare,
            _ => VersionCoordinationPhase.Candidate
        };
        try
        {
            if (phase != VersionCoordinationPhase.Offer)
            {
                await Send(VersionCoordinationPhase.Offer);
                Receive(new(VersionCoordinationPhase.Enrolled, change));
            }
            if (phase is VersionCoordinationPhase.Propose or VersionCoordinationPhase.Prepare)
                await Send(VersionCoordinationPhase.Candidate);
            if (phase == VersionCoordinationPhase.Prepare)
                Receive(new(VersionCoordinationPhase.Propose, change));

            // The peer can already read the frame and reply to it, while
            // the transport still holds the physical flush completion.
            var operation = session.SendVersionCoordinationAsync(new(phase, change), caller.Token).AsTask();
            var held = await ReadVote(new(phase, change));
            Ensure(!operation.IsCompleted);
            if (cut is "cancelled-candidate" or "cancelled-propose")
            {
                caller.Cancel();
                try { await operation.WaitAsync(ct); throw new InvalidOperationException("Expected caller cancellation."); }
                catch (OperationCanceledException) when (caller.IsCancellationRequested && !ct.IsCancellationRequested) { }
            }
            if (cut == "client-proposal")
                Receive(new(VersionCoordinationPhase.Propose, change));
            if (cut == "ready")
                Receive(new(VersionCoordinationPhase.Ready, change, Guid.NewGuid()));

            session.MarkDraining();
            var close = session.SendGoAwayAsync(0, SharpLinkErrorCode.Unavailable, "draining", ct).AsTask();
            Ensure(!close.IsCompleted && !session.TryBeginServerControlReply(ContractBindingWire.InventoryQuery));
            if (cut == "late-enrolled")
                Receive(new(VersionCoordinationPhase.Enrolled, change));
            if (cut == "late-client-proposal")
                Receive(new(VersionCoordinationPhase.Propose, change));
            if (cut == "late-ready")
                Receive(new(VersionCoordinationPhase.Ready, change, Guid.NewGuid()));
            output.Reader.AdvanceTo(held.Buffer.End);
            if (!caller.IsCancellationRequested)
                await operation.WaitAsync(ct);

            if (cut is "candidate" or "cancelled-candidate")
                await Consume(new(VersionCoordinationPhase.Propose, change));
            if (cut is not ("awaiting-proposal" or "awaiting-ready"))
                await Consume(new(VersionCoordinationPhase.Declined, change,
                    DeclineReason: WireVersionDeclineReason.CandidateChanged));
            var last = await output.Reader.ReadAsync(ct);
            var bytes = last.Buffer;
            Ensure(ProtocolV2FrameParser.TryReadFrame(ref bytes, session.RuntimeContext.Protocol, out var header, out _) &&
                header.Type == ProtocolV2FrameType.GoAway && bytes.IsEmpty);
            output.Reader.AdvanceTo(last.Buffer.End);
            await close.WaitAsync(ct);
            Ensure(session.IsConnected && !session.TryBeginServerControlReply(ContractBindingWire.Coordination));
        }
        finally { await output.Reader.CompleteAsync(); }

        async Task Send(VersionCoordinationPhase sent)
        {
            var send = session.SendVersionCoordinationAsync(new(sent, change), ct).AsTask();
            await Consume(new(sent, change));
            await send.WaitAsync(ct);
        }

        void Receive(VersionCoordinationMessage message)
        {
            var encoded = new ArrayBufferWriter<byte>();
            ContractBindingWire.WriteCoordination(encoded, message);
            Ensure(session.OnVersionCoordination(change.Id, new(encoded.WrittenMemory)) is null);
        }

        async Task Consume(VersionCoordinationMessage expected)
        {
            var frame = await ReadVote(expected);
            output.Reader.AdvanceTo(frame.Buffer.End);
        }

        async Task<ReadResult> ReadVote(VersionCoordinationMessage expected)
        {
            var frame = await output.Reader.ReadAsync(ct);
            var bytes = frame.Buffer;
            Ensure(ProtocolV2FrameParser.TryReadFrame(ref bytes, session.RuntimeContext.Protocol, out var header,
                out var payload) && bytes.IsEmpty && header.Type == ContractBindingWire.Coordination &&
                ContractBindingWire.ReadCoordination(header.RequestId, payload) == expected);
            return frame;
        }
    }

    [Test]
    public async Task SealedListenerCannotActivateOrStartAQuery()
    {
        var transport = new TestTransportConnection();
        await using var session = new RpcSession(transport, RpcSessionTestFixture.ServerOptions());
        RpcSessionTestFixture.CompleteHandshake(session, Controls);
        session.BlockVersionTargetBinding(Change);
        await session.SealServerControlRepliesAsync(default);
        await Unavailable(session.SendVersionCoordinationAsync(new(VersionCoordinationPhase.Activated, Change), default).AsTask());
        await Unavailable(session.QueryClientVersionInventoryCoreAsync(Authority, default));
        Ensure(!session.MayBindVersionTarget(Change.Target));
        await session.SendPongWithBackpressureAsync(1);
        Ensure((await transport.TryReadNextSentFrameAsync(Guard))?.Header.Type == ProtocolV2FrameType.Pong);
    }

    private static async Task Unavailable(Task task)
    {
        try { await task.WaitAsync(Guard); }
        catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.Unavailable) { return; }
        throw new InvalidOperationException("The closed control operation was not rejected.");
    }

    private static void Ensure(bool value)
    {
        if (!value)
            throw new InvalidOperationException("Server version control drain order failed.");
    }
}
