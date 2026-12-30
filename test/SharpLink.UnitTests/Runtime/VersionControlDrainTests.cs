using Microsoft.Extensions.Logging.Abstractions;

namespace SharpLink.UnitTests.Runtime;

public sealed partial class VersionControlDrainTests
{
    private const ProtocolV2Capabilities Controls = ProtocolV2Capabilities.HealthCheck |
        ProtocolV2Capabilities.DotNetExtensions | ContractBindingWire.CoordinationCapability |
        ContractBindingWire.TargetDeclarationCapability | ContractBindingWire.OfferAdmissionCapability;
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(3);
    private static readonly VersionSessionAuthority Authority = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
    private static readonly WireVersionTargetDeclaration Declaration = new(42, new(1, 2), new(Guid.NewGuid(), 1));
    private static readonly VersionCoordinationChange Change = new(11, WireVersionInitiator.Server, Authority,
        Declaration.Contract, Declaration.Hash, Declaration.Local, new(Guid.NewGuid(), 2));

    [Test]
    [Arguments("inventory")]
    [Arguments("reverse")]
    [Arguments("schema")]
    [Arguments("target")]
    public async Task PendingReadFailsPromptlyButLateReplyStillNeedsTheExactOperation(string kind)
    {
        var transport = new TestTransportConnection();
        await using var session = Start(transport, server: kind == "reverse");
        Task Read() => kind switch
        {
            "target" => session.DeclareVersionTargetCoreAsync(Declaration, default),
            "schema" => session.QuerySchemaAsync(Declaration.Contract, default).AsTask(),
            "reverse" => session.QueryClientVersionInventoryCoreAsync(Authority, default),
            _ => session.QueryVersionInventoryCoreAsync(default)
        };
        var request = Read();
        var frame = await transport.WaitForSentFrame(kind == "target"
            ? ContractBindingWire.TargetDeclaration : ContractBindingWire.InventoryQuery).WaitAsync(Guard);
        Ensure(!request.IsCompleted);
        session.MarkDraining();
        await ExpectUnavailable(request);
        await ExpectUnavailable(Read());

        var writer = new ArrayBufferWriter<byte>();
        if (kind == "target")
            ContractBindingWire.WriteTargetDeclarationReply(writer, new(Declaration, Authority,
                WireVersionTargetStatus.Observed, Change.Target));
        else if (kind == "schema")
            ContractBindingWire.WriteSchemaResult(writer, SchemaInventoryResult.Failure(SharpLinkErrorCode.NotFound), 1024);
        else
            ContractBindingWire.WriteInventory(writer, Inventory());

        session.EnsureInboundFrameAllowed(kind == "target"
            ? ContractBindingWire.TargetDeclarationReply : ContractBindingWire.InventoryReply);
        void Deliver(ulong id, ReadOnlyMemory<byte> body)
        {
            if (kind == "target")
                session.OnVersionTargetDeclarationReply(id, new(body));
            else
                session.OnVersionInventoryReply(id, new(body));
        }
        var operation = frame.Header.RequestId;
        Reject(() => Deliver(0, writer.WrittenMemory));
        Reject(() => Deliver(operation + 1, writer.WrittenMemory));
        Reject(() => Deliver(operation, writer.WrittenMemory[..^1]));
        Deliver(operation, writer.WrittenMemory);
        Ensure(session.ReadObservedVersionSession() is null);
        await ConfirmConnected(session, transport);
    }

    [Test]
    [Arguments("inventory")]
    [Arguments("schema")]
    [Arguments("target")]
    public async Task ListenerOnlyNegativelyAnswersBeforeGoAwaySeal(string kind)
    {
        var transport = new TestTransportConnection();
        await using var session = Start(transport, server: true);
        session.MarkDraining();
        var target = kind == "target";
        var type = target ? ContractBindingWire.TargetDeclarationReply : ContractBindingWire.InventoryReply;
        bool Accept(ulong id) => target
            ? session.AcceptVersionTargetDeclarationOperation(id)
            : session.AcceptServerInventoryQuery(id);
        ValueTask Reply(ulong id) => kind switch
        {
            "inventory" => session.SendServerInventoryReplyAsync(id, Inventory(), default),
            "schema" => session.SendSchemaReplyAsync(id, SchemaInventoryResult.Failure(SharpLinkErrorCode.NotFound), default),
            _ => session.SendVersionTargetDeclarationReplyAsync(id, new(Declaration, Authority,
                WireVersionTargetStatus.Observed, Change.Target), default)
        };

        session.EnsureInboundFrameAllowed(target ? ContractBindingWire.TargetDeclaration : ContractBindingWire.InventoryQuery);
        Ensure(!Accept(1));
        Reject(() => Accept(1));
        await Reply(1);
        var frame = await transport.WaitForSentFrame(type).WaitAsync(Guard);
        var body = new ReadOnlySequence<byte>(frame.Payload);
        Ensure(frame.Header.RequestId == 1 && (kind switch
        {
            "target" => ContractBindingWire.ReadTargetDeclarationReply(body).Status == WireVersionTargetStatus.NotReady,
            "schema" => ContractBindingWire.ReadSchemaResult(body, Declaration.Contract).Status == SharpLinkErrorCode.Unavailable,
            _ => ContractBindingWire.ReadInventory(body) is { Status: WireVersionInventoryStatus.Unavailable, Entries.Count: 0 }
        }));
        await session.SealServerControlRepliesAsync(default);
        Ensure(!Accept(2));
        await Reply(2);
        await ConfirmConnected(session, transport);
    }

    [Test]
    public async Task LocallyRetiredClientDoesNotAdvertiseAnInventoryOrPermitArbitraryReplies()
    {
        var transport = new TestTransportConnection();
        await using var session = Start(transport);
        session.MarkDraining();
        session.EnsureInboundFrameAllowed(ContractBindingWire.InventoryQuery);
        session.ValidateVersionInventoryQueryAuthority(Authority);
        await session.SendClientInventoryReplyAsync(1, Inventory(), default);
        var response = await transport.WaitForSentFrame(ContractBindingWire.InventoryReply).WaitAsync(Guard);
        var answer = ContractBindingWire.ReadInventory(new(response.Payload));
        Ensure(answer.Authority == Authority && answer.Status == WireVersionInventoryStatus.Unavailable &&
            answer.Entries.Count == 0);

        var writer = session.RentFrameWriter();
        using (writer.BeginPacketScope(ContractBindingWire.InventoryReply, ProtocolV2FrameFlags.None, 2))
            ContractBindingWire.WriteInventory(writer, Inventory());
        Reject(() => session.SendPacket(writer));
        await ConfirmConnected(session, transport);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task LateOfferIsDeclinedWithoutEnrollmentOrPolicy(bool receivedBeforeDrain)
    {
        var transport = new TestTransportConnection();
        await using var session = Start(transport);
        var waiting = session.ReadVersionCoordinationAsync(default).AsTask();
        Task? pending = null;
        if (receivedBeforeDrain)
            pending = Deliver(session, new(VersionCoordinationPhase.Offer, Change), () => VersionCoordinationPolicy.Automatic);
        session.MarkDraining();
        if (!receivedBeforeDrain)
            pending = Deliver(session, new(VersionCoordinationPhase.Offer, Change),
                () => throw new InvalidOperationException("No policy after drain."));
        await pending!.WaitAsync(Guard);
        await ExpectUnavailable(waiting);
        var receipt = await transport.WaitForSentFrame(ContractBindingWire.Coordination).WaitAsync(Guard);
        var negative = ContractBindingWire.ReadCoordination(receipt.Header.RequestId, new(receipt.Payload));
        Ensure(negative.Phase == VersionCoordinationPhase.Declined && negative.Change == Change &&
            !session.VersionOfferPendingForDiagnostics);
        Reject(() => _ = Deliver(session, new(VersionCoordinationPhase.Offer, Change)));
        Reject(() => _ = Deliver(session, new(VersionCoordinationPhase.Candidate, Change)));
        await ConfirmConnected(session, transport);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task EnrolledClientCompletesTheStrictProposalSequenceWithoutApproving(bool candidateBeforeDrain)
    {
        var transport = new TestTransportConnection();
        await using var client = Start(transport);
        await using var listener = Start(new TestTransportConnection(), server: true);
        var change = Change with { Initiator = WireVersionInitiator.Client };
        using var scope = client.EnterVersionCoordination(VersionCoordinationPolicy.Manual, change.Initiator,
            (_, _) => throw new InvalidOperationException("A draining client must never approve a change."));
        await Deliver(client, new(VersionCoordinationPhase.Offer, change), () => VersionCoordinationPolicy.Manual)!
            .WaitAsync(Guard);
        await ExpectStrictReceipt(VersionCoordinationPhase.Enrolled);

        var candidate = new VersionCoordinationMessage(VersionCoordinationPhase.Candidate, change);
        if (candidateBeforeDrain)
            Ensure(Deliver(client, candidate) is null);
        client.MarkDraining();
        if (candidateBeforeDrain)
        {
            // The coordinator observes drain while waiting to send Propose.
            await ExpectUnavailable(client.ReadVersionCoordinationAsync(default).AsTask());
            await client.SettleDrainingVersionAsync();
        }
        else
        {
            Reject(() => _ = Deliver(client, candidate with { Change = change with { Contract = 43 } }));
            await Deliver(client, candidate)!.WaitAsync(Guard);
        }
        // A strict 4.0 receiver will reject an early Declined here.
        await ExpectStrictReceipt(VersionCoordinationPhase.Propose);
        Reject(() => _ = Deliver(client, candidate));
        var prepare = new VersionCoordinationMessage(VersionCoordinationPhase.Prepare, change);
        Reject(() => _ = Deliver(client, prepare with { Change = change with { Id = change.Id + 1 } }));
        await Deliver(client, prepare)!.WaitAsync(Guard);
        await ExpectStrictReceipt(VersionCoordinationPhase.Declined);
        Reject(() => _ = Deliver(client, new(VersionCoordinationPhase.Activated, change)));
        Ensure(listener.IsConnected);
        await ConfirmConnected(client, transport);

        async Task ExpectStrictReceipt(VersionCoordinationPhase expected)
        {
            var frame = await transport.WaitForSentFrame(ContractBindingWire.Coordination).WaitAsync(Guard);
            _ = listener.OnVersionCoordination(frame.Header.RequestId, new(frame.Payload));
            var observed = await listener.ReadVersionCoordinationAsync(change, expected, default).AsTask().WaitAsync(Guard);
            Ensure(observed.Phase == expected && observed.ClientRegistration == default);
        }
    }

    [Test]
    public async Task ManualVoteRetirementSurvivesStoppingBeforeLifetimeCancellation()
    {
        var clock = new ManualTimeProvider();
        using var context = new SharpLinkRuntimeContextBuilder().UseTimeProvider(clock)
            .Build(includeGeneratedAssemblyCatalog: false);
        await using var session = new RpcSession(new TestTransportConnection(), RpcSessionTestFixture.ClientOptions(context));
        RpcSessionTestFixture.CompleteHandshake(session, Controls);
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<SharpLinkVersionDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        async ValueTask<SharpLinkVersionDecision> Approve(VersionCoordinationChange _, CancellationToken token)
        {
            started.SetResult(token);
            return await release.Task.WaitAsync(token);
        }

        using var scope = session.EnterVersionCoordination(VersionCoordinationPolicy.Manual, Change.Initiator, Approve);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(session.LifetimeToken);
        using var voting = CancellationTokenSource.CreateLinkedTokenSource(budget.Token, scope.DrainToken);
        var vote = voting.Token;
        var decision = scope.DecideAsync(Change, NullLogger.Instance,
            RpcDeadline.Create(VersionApprovalScheduler.ControlTimeout, clock), vote).AsTask();
        try
        {
            var application = await started.Task.WaitAsync(Guard);
            Ensure(!application.IsCancellationRequested && !decision.IsCompleted);
            session.MarkDraining();
            // Stop after phase publication, before DisposeAsync cancels the lifetime.
            session.BeginShutdown();
            try
            {
                _ = await decision.WaitAsync(Guard);
                throw new InvalidOperationException("The manual vote outlived its physical session.");
            }
            catch (OperationCanceledException error) when (error.CancellationToken == vote)
            {
                Ensure(session.ProtocolPhase == RpcSessionProtocolPhase.Stopping &&
                    !session.EndsVersionControlDuringDrain(error) && !session.LifetimeToken.IsCancellationRequested &&
                    !budget.IsCancellationRequested && scope.DrainToken.IsCancellationRequested &&
                    vote.IsCancellationRequested && application.IsCancellationRequested);
                var failure = scope.GetRetirementFailure(error, vote, default, default);
                Ensure(failure is { Code: SharpLinkErrorCode.Unavailable } && ReferenceEquals(failure.InnerException, error));
                var canceled = new CancellationToken(canceled: true);
                Ensure(scope.GetRetirementFailure(error, vote, canceled, default) is null);
                Ensure(scope.GetRetirementFailure(error, vote, default, canceled) is null);
                Ensure(scope.GetRetirementFailure(new OperationCanceledException(canceled), vote, default, default) is null);
            }
        }
        finally { release.TrySetResult(SharpLinkVersionDecision.Reject); }
    }

    [Test]
    public async Task ServerDrainRejectsMismatchedLateVotesAndConsumesOneMatchingVote()
    {
        var transport = new TestTransportConnection();
        await using var session = Start(transport, server: true);
        using var scope = session.EnterVersionCoordination(
            VersionCoordinationPolicy.Automatic, WireVersionInitiator.Server, null);
        var suspendedDecision = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = scope.DrainToken.Register(() => suspendedDecision.TrySetResult());
        await session.SendVersionCoordinationAsync(new(VersionCoordinationPhase.Offer, Change), default);
        var waiting = session.ReadVersionCoordinationAsync(Change, VersionCoordinationPhase.Enrolled, default).AsTask();
        session.MarkDraining();
        await ExpectUnavailable(waiting);
        await suspendedDecision.Task.WaitAsync(Guard);
        var vote = new VersionCoordinationMessage(VersionCoordinationPhase.Enrolled, Change);
        Reject(() => _ = Deliver(session, vote with { Change = Change with { Id = Change.Id + 1 } }));
        Reject(() => _ = Deliver(session, vote with { Phase = VersionCoordinationPhase.Ready, ClientRegistration = Guid.NewGuid() }));
        Reject(() => _ = Deliver(session, vote with { Phase = VersionCoordinationPhase.Prepare }));
        if (Deliver(session, vote) is { } settled)
            await settled.WaitAsync(Guard);
        Reject(() => _ = Deliver(session, vote));
        await ConfirmConnected(session, transport);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DrainRetainsRoleAndCapabilityChecks(bool server)
    {
        var transport = new TestTransportConnection();
        await using var session = Start(transport, server, ProtocolV2Capabilities.None);
        session.MarkDraining();
        Reject(() => session.EnsureInboundFrameAllowed(ProtocolV2FrameType.HealthCheck));
        Reject(() => session.EnsureInboundFrameAllowed(ContractBindingWire.TargetDeclaration));
        Reject(() => session.EnsureInboundFrameAllowed(ContractBindingWire.TargetDeclarationReply));
        Reject(() => session.EnsureInboundFrameAllowed(ContractBindingWire.Coordination));
        await ConfirmConnected(session, transport);
    }

    [Test]
    public async Task NegotiatedListenerAcceptsAnInflightHealthCheckDuringDrain()
    {
        var transport = new TestTransportConnection();
        await using var session = Start(transport, server: true);
        session.MarkDraining();
        session.EnsureInboundFrameAllowed(ProtocolV2FrameType.HealthCheck);
        await session.SendHealthResponseWithBackpressureAsync(17, SharpLinkHealthStatus.Draining);
        var receipt = await transport.WaitForSentFrame(ProtocolV2FrameType.HealthResponse).WaitAsync(Guard);
        Ensure(receipt.Header.RequestId == 17 &&
            ProtocolV2PayloadCodec.ReadHealthResponse(new(receipt.Payload)).Status == SharpLinkHealthStatus.Draining);
        Reject(() => session.EnsureInboundFrameAllowed(ContractBindingWire.TargetDeclarationReply));
        await ConfirmConnected(session, transport);
    }

    private static RpcSession Start(TestTransportConnection transport, bool server = false,
        ProtocolV2Capabilities capabilities = Controls)
    {
        var session = new RpcSession(transport,
            server ? RpcSessionTestFixture.ServerOptions() : RpcSessionTestFixture.ClientOptions());
        RpcSessionTestFixture.CompleteHandshake(session, capabilities);
        return session;
    }

    private static WireVersionInventorySnapshot Inventory() => new(Authority, Authority.RegistryEpoch, 1,
        WireVersionInventoryStatus.Current, [new(Change.Contract, Change.Hash, Change.Target)]);

    private static Task? Deliver(RpcSession session, VersionCoordinationMessage message,
        Func<VersionCoordinationPolicy>? policy = null)
    {
        var writer = new ArrayBufferWriter<byte>();
        ContractBindingWire.WriteCoordination(writer, message);
        session.EnsureInboundFrameAllowed(ContractBindingWire.Coordination);
        return session.OnVersionCoordination(message.Change.Id, new(writer.WrittenMemory), policy);
    }

    private static async Task ConfirmConnected(RpcSession session, TestTransportConnection transport)
    {
        Ensure(session.IsConnected && session.ProtocolPhase == RpcSessionProtocolPhase.Draining);
        await session.SendPongWithBackpressureAsync(42);
        await transport.WaitForSentFrame(ProtocolV2FrameType.Pong).WaitAsync(Guard);
    }

    private static void Reject(Action invalid)
    {
        try { invalid(); }
        catch (SharpLinkException e) when (e.Code == SharpLinkErrorCode.ProtocolViolation) { return; }
        throw new InvalidOperationException("An invalid control frame was accepted while draining.");
    }

    private static async Task ExpectUnavailable(Task pending)
    {
        try { await pending.WaitAsync(Guard); }
        catch (SharpLinkException e) when (e.Code == SharpLinkErrorCode.Unavailable) { return; }
        throw new InvalidOperationException("The draining control operation did not settle as unavailable.");
    }

    private static void Ensure(bool condition, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(condition))] string? expression = null)
    {
        if (!condition)
            throw new InvalidOperationException(expression);
    }
}
