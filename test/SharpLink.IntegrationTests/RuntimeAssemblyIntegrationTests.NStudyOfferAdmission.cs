namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    [Test]
    [NotInParallel]
    [Arguments("tcp")]
    [Arguments("shared-memory")]
    public Task NStudyUnpairedServerOfferDeclinesBeforeCandidateAndKeepsOldRoutes(string transport)
        => WithNStudyCoordinationPeersAsync(transport, VersionCoordinationPolicy.Manual, twoPeers: false,
            VerifyNStudyServerOfferAsync, configureClient: ConfigureNStudyClientClock);

    private static async Task VerifyNStudyServerOfferAsync(
        NStudyCoordinationFixture fixture, NStudyTrace trace, CancellationToken ct)
    {
        var (server, contracts, oldAssembly, newAssembly, oldType, newType, peer, _, _) = fixture;
        var (client, session, connection, a1, b1, receiver, b) = peer;
        var a = receiver.Service;
        var priorBind = session.ContractBindOperationForDiagnostics;
        var clock = NStudyTimerClock(session);
        var decisions = 0;
        Ensure(session.SupportsVersionOfferAdmission && connection.Session.SupportsVersionOfferAdmission,
            "actual peers negotiate the optional offer entry");
        ValueTask<bool> Approve(VersionCoordinationChange _, CancellationToken __)
        {
            Interlocked.Increment(ref decisions);
            return ValueTask.FromResult(true);
        }
        Task<ServerVersionActivation> Offer() => server.StageVersionReplacementAsync(connection, oldAssembly,
            newAssembly, a1.Contract, WireVersionInitiator.Server, Approve, TimeSpan.FromSeconds(15), ct);

        using (var leaveBeforeOffer = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            var enrollment = client.NegotiateVersionReplacementAsync(WireVersionInitiator.Server, Approve, leaveBeforeOffer.Token);
            Ensure(!enrollment.IsCompleted, "ordinary client enrollment is waiting for the first offer");
            leaveBeforeOffer.Cancel();
            try
            {
                _ = await enrollment.WaitAsync(ct);
                throw new InvalidOperationException("Expected caller cancellation of the unclaimed enrollment.");
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            Ensure(ReferenceEquals(session, NStudyClientSession(client)) && await b.TouchAsync(1, ct) == 101,
                "a canceled unclaimed enrollment does not create an ambiguous physical transaction");
        }

        var expected = new[]
        {
            (VersionCoordinationPolicy.Disabled, WireVersionDeclineReason.PeerDisabled),
            (VersionCoordinationPolicy.Manual, WireVersionDeclineReason.ApprovalRequired),
            (VersionCoordinationPolicy.Automatic, WireVersionDeclineReason.PeerNotEnrolled)
        };
        foreach (var (mode, reason) in expected)
        {
            client.VersionCoordinationMode = mode;
            var pending = Offer();
            if (mode != VersionCoordinationPolicy.Disabled)
            {
                await WaitForNStudyAsync(() => session.VersionOfferPendingForDiagnostics, ct);
                Ensure(!pending.IsCompleted && await b.TouchAsync(2, ct) == 102,
                    "the actual receive loop can dispatch B during a bounded offer rendezvous");
                await AdvanceNStudyTimerAsync(clock, NStudyEnrollmentWindow, ct, () =>
                    session.VersionOfferPendingForDiagnostics && !pending.IsCompleted && decisions == 0);
            }
            var denied = await pending.WaitAsync(TimeSpan.FromSeconds(3), ct);
            Ensure(!denied.Replacement.Succeeded && denied.DeclineReason == reason && denied.Change is not null &&
                   decisions == 0 && NStudyCount(newType, "Created") == 0 &&
                   server.ReadVersionTarget(oldAssembly, a1.Contract) == a1.Target &&
                   session.CapturePreparedBinding(a1.Contract) == a1.BindingId &&
                   session.CapturePreparedBinding(b1.Contract) == b1.BindingId &&
                   session.ContractBindOperationForDiagnostics == priorBind &&
                   !session.VersionOfferPendingForDiagnostics &&
                   ReferenceEquals(session, NStudyClientSession(client)) &&
                   await InvokeValueTaskAsync<int>(a, contracts.ContractType, "UnaryAsync", 3, ct) == 4 &&
                   await b.TouchAsync(3, ct) == 103,
                "no application participation gives a scoped refusal without running either policy or disconnecting");
            trace.Record($"Unpaired{mode}OfferRefusedBeforeCandidate", a1, b1);
        }

        client.VersionCoordinationMode = VersionCoordinationPolicy.Manual;
        var stagedFirst = Offer();
        await WaitForNStudyAsync(() => session.VersionOfferPendingForDiagnostics, ct);
        var joined = client.NegotiateVersionReplacementAsync(WireVersionInitiator.Server, Approve, ct);
        var activated = await joined.WaitAsync(ct) ?? throw new InvalidOperationException("Expected actual client enrollment.");
        var installed = await stagedFirst.WaitAsync(ct);
        EnsureReplacementReleased(installed.Replacement, "a server-first offer enrolls a participating client and replaces once");
        Ensure(decisions == 2 && activated.Binding.Authority == a1.Authority &&
               activated.Binding.Target == server.ReadVersionTarget(newAssembly, a1.Contract) &&
               session.ContractBindOperationForDiagnostics == priorBind + 1 &&
               !connection.PreparedBindings.HasOpenTarget(a1.Target) &&
               ReferenceEquals(session, NStudyClientSession(client)) &&
               await InvokeValueTaskAsync<int>(a, contracts.ContractType, "UnaryAsync", 4, ct) == 5 &&
               await b.TouchAsync(4, ct) == 104 && NStudyCount(oldType, "Disposed") == 1,
            "a later explicit participant completes the ordinary exact commit on its original Session");
        trace.Record("ExplicitClientEnrollmentCompletesAfterEarlierScopedRefusals", a1, activated.Binding);
    }

    [Test]
    [NotInParallel]
    [Arguments("tcp")]
    [Arguments("shared-memory")]
    public Task NStudyPrimaryOfferRefusalDoesNotAbandonEnrolledFollower(string transport)
    {
        var firstClient = true;
        return WithNStudyCoordinationPeersAsync(transport, VersionCoordinationPolicy.Manual, twoPeers: true,
            VerifyNStudyOfferCohortAsync, configureClient: builder =>
            {
                // The enrolled follower keeps its own ordinary control deadline.
                if (firstClient)
                    ConfigureNStudyClientClock(builder);
                firstClient = false;
            });
    }

    private static async Task VerifyNStudyOfferCohortAsync(
        NStudyCoordinationFixture fixture, NStudyTrace trace, CancellationToken ct)
    {
        var (server, _, oldAssembly, newAssembly, _, _, lead, followerOrNull, _) = fixture;
        var follower = followerOrNull ?? throw new InvalidOperationException("Expected a second real peer.");
        static ValueTask<bool> Approve(VersionCoordinationChange _, CancellationToken __) => ValueTask.FromResult(true);
        var followers = follower.Client.NegotiateVersionReplacementAsync(WireVersionInitiator.Server, Approve, ct);
        var clock = NStudyTimerClock(lead.Session);
        var replacing = server.StageVersionReplacementOnSessionsAsync([
            new(lead.ServerConnection, WireVersionInitiator.Server, Approve),
            new(follower.ServerConnection, WireVersionInitiator.Server, Approve)
        ], oldAssembly, newAssembly, lead.A.Contract, TimeSpan.FromSeconds(15), ct);
        if (clock is not null)
        {
            await WaitForNStudyAsync(() => lead.Session.VersionOfferPendingForDiagnostics, ct);
            Ensure(!replacing.IsCompleted, "the primary offer is awaiting enrollment");
            await AdvanceNStudyTimerAsync(clock, NStudyEnrollmentWindow, ct, () =>
                lead.Session.VersionOfferPendingForDiagnostics && !replacing.IsCompleted);
        }
        var replaced = await replacing;
        Ensure(await followers.WaitAsync(ct) is null && !replaced.Replacement.Succeeded &&
               replaced.Peers.Count == 2 && replaced.Peers[0].DeclineReason == WireVersionDeclineReason.ApprovalRequired &&
               replaced.Peers[1].DeclineReason == WireVersionDeclineReason.CandidateChanged &&
               replaced.Peers.All(outcome => !outcome.ActivationSent && !outcome.Terminated) &&
               server.ReadVersionTarget(oldAssembly, lead.A.Contract) == lead.A.Target &&
               ReferenceEquals(lead.Session, NStudyClientSession(lead.Client)) &&
               ReferenceEquals(follower.Session, NStudyClientSession(follower.Client)) &&
               lead.Session.CapturePreparedBinding(lead.A.Contract) == lead.A.BindingId &&
               follower.Session.CapturePreparedBinding(follower.A.Contract) == follower.A.BindingId &&
               await lead.Sibling.TouchAsync(5, ct) == 105 && await follower.Sibling.TouchAsync(6, ct) == 106,
            "primary nonparticipation settles an already-enrolled follower before any abandoned Candidate");
        trace.Record("PrimaryRefusalSettlesEnrolledFollowerAcrossRealSessions", lead.A, follower.A);
    }
}
