using System.IO.Pipelines;

namespace SharpLink.UnitTests.Runtime;

public sealed partial class VersionControlDrainTests
{
    [Test]
    public async Task ClosingThePhysicalSessionWhileARefusalFlushesSettlesTheRetiredVote()
    {
        var input = new Pipe();
        var output = new Pipe(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1,
            useSynchronizationContext: false));
        await using var client = RpcSessionTestFixture.CreateSessionOverTestTransport("vote-close",
            input.Reader, output.Writer, RpcSessionTestFixture.ClientOptions(), completeHandshake: false);
        RpcSessionTestFixture.CompleteHandshake(client, Controls);
        try
        {
            client.MarkDraining();
            var receipt = Deliver(client, new(VersionCoordinationPhase.Offer, Change))!;
            var read = await output.Reader.ReadAsync().AsTask().WaitAsync(Guard);
            var bytes = read.Buffer;
            Ensure(!receipt.IsCompleted && client.QueuedSendBytes > 0 &&
                ProtocolV2FrameParser.TryReadFrame(ref bytes, client.RuntimeContext.Protocol, out var header, out var payload) &&
                header.Type == ContractBindingWire.Coordination && bytes.IsEmpty &&
                ContractBindingWire.ReadCoordination(header.RequestId, payload) ==
                    new VersionCoordinationMessage(VersionCoordinationPhase.Declined, Change,
                        DeclineReason: WireVersionDeclineReason.CandidateChanged));

            // The reader still owns these bytes, so only closing the session can end this flush.
            await client.DisposeAsync().AsTask().WaitAsync(Guard);
            await receipt.WaitAsync(Guard);
            Ensure(!client.IsConnected && client.LifetimeToken.IsCancellationRequested && client.QueuedSendBytes == 0);
            output.Reader.AdvanceTo(read.Buffer.End);
        }
        finally
        {
            await output.Reader.CompleteAsync();
            await input.Writer.CompleteAsync();
        }
    }

    [Test]
    [Arguments("propose", false, "cancel")]
    [Arguments("propose", true, "cancel")]
    [Arguments("ready", false, "cancel")]
    [Arguments("ready", true, "cancel")]
    [Arguments("decline", false, "cancel")]
    [Arguments("decline", true, "cancel")]
    [Arguments("enroll", false, "local")]
    [Arguments("enroll", true, "local")]
    [Arguments("ready", false, "local")]
    [Arguments("ready", true, "local")]
    [Arguments("ready", false, "remote")]
    [Arguments("propose", false, "late-goaway")]
    public async Task DrainSettlesOnlyUnadmittedClientVotes(string kind, bool admitted, string stop)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var caller = new CancellationTokenSource();
        var ct = guard.Token;
        using var context = new SharpLinkRuntimeContextBuilder()
            .Configure(options => options.FlowControl.MaxSendQueueBytes = 1024)
            .Build(includeGeneratedAssemblyCatalog: false);
        var input = new Pipe();
        var output = new Pipe(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1,
            useSynchronizationContext: false));
        await using var client = RpcSessionTestFixture.CreateSessionOverTestTransport("vote-order",
            input.Reader, output.Writer, RpcSessionTestFixture.ClientOptions(context), completeHandshake: false);
        RpcSessionTestFixture.CompleteHandshake(client, Controls);
        await using var listener = Start(new TestTransportConnection(), server: true);
        var change = Change with { Initiator = WireVersionInitiator.Client };
        var proposal = new VersionCoordinationMessage(VersionCoordinationPhase.Propose, change);
        var refusal = new VersionCoordinationMessage(VersionCoordinationPhase.Declined, change,
            DeclineReason: WireVersionDeclineReason.CandidateChanged);
        var vote = kind switch
        {
            "enroll" => new VersionCoordinationMessage(VersionCoordinationPhase.Enrolled, change),
            "propose" => proposal,
            "ready" => new VersionCoordinationMessage(VersionCoordinationPhase.Ready, change, Guid.NewGuid()),
            _ => refusal with { DeclineReason = WireVersionDeclineReason.Policy }
        };
        using var scope = client.EnterVersionCoordination(VersionCoordinationPolicy.Automatic, change.Initiator, null);
        try
        {
            if (kind != "enroll")
            {
                var enrollment = ReceiveOffer();
                await ReadVote(new(VersionCoordinationPhase.Enrolled, change));
                await enrollment.WaitAsync(ct);
                await DeliverPhase(VersionCoordinationPhase.Candidate);
                if (kind != "propose")
                {
                    var send = client.SendVersionCoordinationAsync(proposal, ct).AsTask();
                    await ReadVote(proposal);
                    await send.WaitAsync(ct);
                    await DeliverPhase(VersionCoordinationPhase.Prepare);
                }
            }

            // Hold the physical flush, with either the full ordinary lane or
            // enough spare capacity for the vote to enter the FIFO behind it.
            var heldBytes = admitted ? 64 : 768;
            var blocker = SendStreamFrame(heldBytes);
            var first = await output.Reader.ReadAsync(ct);
            Ensure(first.Buffer.Length == heldBytes && client.QueuedSendBytes == heldBytes);
            var pending = kind == "enroll" ? ReceiveOffer() :
                client.SendVersionCoordinationAsync(vote, caller.Token).AsTask();
            Ensure(!pending.IsCompleted && (client.QueuedSendBytes > heldBytes) == admitted);
            Ensure(client.CaptureBackpressuredSendDrain().IsCompleted == admitted);

            if (stop == "remote")
                client.ObserveVersionGoAway();
            client.MarkDraining();
            if (stop == "cancel")
                caller.Cancel();
            // Automatic enrollment already catches the cancelled send and
            // settles the offer, without the application coordinator.
            if (kind != "enroll" && (!admitted || stop == "cancel"))
            {
                try { await pending.WaitAsync(ct); throw new InvalidOperationException("Expected cancellation."); }
                catch (OperationCanceledException error) when (!ct.IsCancellationRequested &&
                    client.EndsVersionControlDuringDrain(error))
                { }
            }
            else
                Ensure(!pending.IsCompleted);

            var settle = kind == "enroll" ? pending : client.SettleDrainingVersionAsync();
            Ensure(settle.IsCompletedSuccessfully == (kind != "enroll" && (admitted || stop == "remote")));
            if (stop == "late-goaway")
                client.ObserveVersionGoAway();
            if (stop is "remote" or "late-goaway")
                await settle.WaitAsync(ct);
            output.Reader.AdvanceTo(first.Buffer.End);
            await blocker.WaitAsync(ct);
            if (stop is not ("remote" or "late-goaway"))
                await ReadVote(admitted ? vote : kind == "propose" ? proposal : refusal);
            await settle.WaitAsync(ct);
            if (kind != "enroll" && admitted && stop != "cancel")
                await pending.WaitAsync(ct);

            if (kind == "propose" && stop != "late-goaway")
            {
                var decline = Deliver(client, new(VersionCoordinationPhase.Prepare, change))!;
                await ReadVote(refusal);
                await decline.WaitAsync(ct);
            }
            if (kind == "ready" && admitted)
                await Deliver(client, new(VersionCoordinationPhase.Activated, change))!.WaitAsync(ct);

            // Any duplicate or withdrawn vote would precede this stream tail.
            await client.SettleDrainingVersionAsync().WaitAsync(ct);
            var tail = SendStreamFrame(32);
            var last = await output.Reader.ReadAsync(ct);
            var bytes = last.Buffer;
            Ensure(ProtocolV2FrameParser.TryReadFrame(ref bytes, context.Protocol, out var header, out _) &&
                header.Type == ProtocolV2FrameType.StreamData && bytes.IsEmpty);
            output.Reader.AdvanceTo(last.Buffer.End);
            await tail.WaitAsync(ct);
            Ensure(client.IsConnected && listener.IsConnected && client.QueuedSendBytes == 0);
        }
        finally
        {
            await output.Reader.CompleteAsync();
            await input.Writer.CompleteAsync();
        }

        Task ReceiveOffer() => Deliver(client, new(VersionCoordinationPhase.Offer, change),
            () => VersionCoordinationPolicy.Automatic)!;

        async Task DeliverPhase(VersionCoordinationPhase phase)
        {
            Ensure(Deliver(client, new(phase, change)) is null);
            await client.ReadVersionCoordinationAsync(change, phase, ct);
        }

        async Task ReadVote(VersionCoordinationMessage expected)
        {
            var read = await output.Reader.ReadAsync(ct);
            var bytes = read.Buffer;
            Ensure(ProtocolV2FrameParser.TryReadFrame(ref bytes, context.Protocol, out var header, out var payload) &&
                header.Type == ContractBindingWire.Coordination && bytes.IsEmpty);
            Ensure(listener.OnVersionCoordination(header.RequestId, payload) is null);
            output.Reader.AdvanceTo(read.Buffer.End);
            Ensure(await listener.ReadVersionCoordinationAsync(change, expected.Phase, ct) == expected);
        }

        Task SendStreamFrame(int length)
        {
            var writer = client.RentFrameWriter();
            using (writer.BeginPacketScope(ProtocolV2FrameType.StreamData, ProtocolV2FrameFlags.None, 42))
            {
                var payload = length - ProtocolV3Constants.HeaderBytes;
                writer.GetSpan(payload)[..payload].Clear();
                writer.Advance(payload);
            }
            return client.SendPacketAndFlushAsync(writer, ct).AsTask();
        }
    }
}
