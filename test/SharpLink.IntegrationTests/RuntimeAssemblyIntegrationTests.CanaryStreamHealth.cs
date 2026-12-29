namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    [Test]
    [NotInParallel]
    [Arguments("tcp", false)]
    [Arguments("tcp", true)]
    [Arguments("shared-memory", false)]
    [Arguments("shared-memory", true)]
    public Task CandidateFailureAfterFirstStreamItemRollsBackTheNextSelection(string transport, bool duplex)
        => WithNStudyCoordinationPeersAsync(transport, VersionCoordinationPolicy.Manual, twoPeers: false,
            async (fixture, _, ct) =>
            {
                var (server, contracts, primary, candidate, before, after, first, _, _) = fixture;
                var (client, session, peer, a, b, receiver, sibling) = first;
                var policy = new SharpLinkHealthGenerationRouter(new SharpLinkWeightedGenerationRouter(100),
                    sampleSize: 1, failurePercent: 100);
                Ensure((await server.StageCanaryAsync(primary, candidate)).Succeeded &&
                       await client.PrepareCanaryAsync(a.Contract, policy, ct), "bind a monitored candidate");
                var binds = session.ContractBindOperationForDiagnostics;
                var contract = contracts.ContractType;
                after.GetMethod("HoldStreamFailureAfterFirst")!.Invoke(null, null);
                var stream = duplex
                    ? InvokeStream(receiver.Service, contract, "DuplexAsync", Values(21), ct)
                    : InvokeStream(receiver.Service, contract, "ThrowingServerStreamAsync", ct);
                await using var reader = stream.GetAsyncEnumerator(ct);
                try
                {
                    Ensure(await reader.MoveNextAsync() && reader.Current == (duplex ? 42 : 1),
                        "R2 delivered its first item before the terminal error");
                    Ensure(!policy.IsRolledBack, "an item is not a terminal sample");
                }
                finally { after.GetMethod("ReleaseStreamFailure")!.Invoke(null, null); }

                try
                {
                    await reader.MoveNextAsync();
                    throw new InvalidOperationException("The terminal stream failure must reach the reader.");
                }
                catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.Internal) { }
                Ensure(policy.IsRolledBack, "StreamComplete with Error is one failed candidate sample");
                await InvokeValueTaskAsync(receiver.Service, contract, "NoReturnAsync", 1, ct);
                Ensure(NStudyCount(before, "Notifications") == 1 && NStudyCount(after, "Notifications") == 0 &&
                       session.ContractBindOperationForDiagnostics == binds && ReferenceEquals(session, NStudyClientSession(client)) &&
                       session.CapturePreparedBinding(b.Contract) == b.BindingId && await sibling.TouchAsync(1, ct) == 101,
                    "R1 serves the next call on the same connection while the sibling is unaffected");
                await WaitForNStudyAsync(() => peer.PreparedBindings.Snapshot(a.Contract) == (2, 0, 0), ct);
            });
}
