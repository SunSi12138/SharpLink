namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    [Test]
    [NotInParallel]
    [Arguments("tcp", "cancel")]
    [Arguments("shared-memory", "cancel")]
    [Arguments("tcp", "replace")]
    [Arguments("shared-memory", "replace")]
    [Arguments("tcp", "stop")]
    [Arguments("shared-memory", "stop")]
    public Task CanaryBindAckHonorsCancellationAndCurrentWatchWhilePrimaryStreams(string transport, string action)
    {
        var writer = new NStudyOutboundProbe(frame => frame.Header.Type == ContractBindingWire.BindAck);
        return WithNStudyCoordinationPeersAsync(transport, VersionCoordinationPolicy.Manual, twoPeers: false,
            (fixture, _, ct) => CheckDelayedCanaryBindAsync(fixture, writer, action, ct),
            decorateServerTransport: listener => new NStudyFenceListener(listener, writer));
    }

    private static async Task CheckDelayedCanaryBindAsync(NStudyCoordinationFixture fixture,
        NStudyOutboundProbe writer, string action, CancellationToken ct)
    {
        var (server, contracts, primary, candidate, before, after, first, _, _) = fixture;
        var (client, session, peer, a, b, receiver, sibling) = first;
        var route = session.CapturePreparedRoute(a.Contract);
        var initialBinds = session.ContractBindOperationForDiagnostics;
        var original = new SharpLinkWeightedGenerationRouter(100);
        var replacement = new SharpLinkWeightedGenerationRouter(0);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(ct);
        before.GetMethod("HoldServerOutputResource")!.Invoke(null, null);
        await using var stream = InvokeStream(receiver.Service, contracts.ContractType, "ServerStreamAsync", 2, ct)
            .GetAsyncEnumerator(ct);
        try
        {
            Ensure(await stream.MoveNextAsync() && stream.Current == 0, "an actual R1 stream is open");
            await ReadNStudyTask(before, "ServerOutputAwaitingItem").WaitAsync(ct);
            Ensure((await server.StageCanaryAsync(primary, candidate)).Succeeded, "publish a compatible R2");
            var target = server.ReadVersionTarget(candidate, a.Contract);
            writer.StartRecording();
            Task<bool>? preparing = null;
            if (action == "cancel")
                preparing = client.PrepareCanaryAsync(a.Contract, original, caller.Token).AsTask();
            else
                client.WatchCanary(a.Contract, original);

            await writer.FlushEntered.Task.WaitAsync(ct);
            Ensure(peer.PreparedBindings.Snapshot().Open == 3 && peer.PreparedBindings.HasOpenTarget(target) &&
                   route.Candidate is null && session.ContractBindOperationForDiagnostics == initialBinds + 1,
                "the server granted R2 but its BindAck is held at the real transport");

            if (preparing is not null)
            {
                await caller.CancelAsync();
                await ExpectNStudyCallerCancellation(preparing, caller.Token, ct);
                Ensure(session.IsConnected && !writer.ContinueFlush.Task.IsCompleted && route.IsOpenOn(session),
                    "cancellation returns while the reply is still held, without retiring R1");
            }
            else
                client.WatchCanary(a.Contract, action == "replace" ? replacement : null);

            writer.Release();
            if (action == "replace")
            {
                await WaitForNStudyAsync(() => route.Candidate is not null, ct);
                Ensure(session.ContractBindOperationForDiagnostics == initialBinds + 2 &&
                       peer.PreparedBindings.Snapshot().Open == 3 && route.Candidate!.Target == target,
                    "the replacement watch gets its own grant after returning the superseded grant");
            }
            else
            {
                await WaitForNStudyAsync(() => route.Candidate is not null || !peer.PreparedBindings.HasOpenTarget(target), ct);
                Ensure(route.Candidate is null && peer.PreparedBindings.Snapshot().Open == 2 &&
                       session.ContractBindOperationForDiagnostics == initialBinds + 1,
                    "the late R2 grant is returned without installing it or retrying");
            }

            await InvokeValueTaskAsync(receiver.Service, contracts.ContractType, "NoReturnAsync", 1, ct);
            Ensure(NStudyCount(before, "Notifications") == 1 && NStudyCount(after, "Notifications") == 0,
                "the superseded 100 percent router must not send the next call to R2");
            if (action == "replace")
            {
                replacement.CanaryWeightPercent = 100;
                await InvokeValueTaskAsync(receiver.Service, contracts.ContractType, "NoReturnAsync", 1, ct);
                Ensure(NStudyCount(before, "Notifications") == 1 && NStudyCount(after, "Notifications") == 1,
                    "only the replacement router controls the new pair");
            }

            before.GetMethod("ReleaseServerOutput")!.Invoke(null, null);
            before.GetMethod("FinishServerOutputCleanup")!.Invoke(null, null);
            Ensure(await stream.MoveNextAsync() && stream.Current == 1 && !await stream.MoveNextAsync() &&
                   ReferenceEquals(NStudyClientSession(client), session) && route.IsOpenOn(session) &&
                   session.CapturePreparedBinding(a.Contract) == a.BindingId &&
                   session.CapturePreparedBinding(b.Contract) == b.BindingId && await sibling.TouchAsync(1, ct) == 101,
                "R1 finishes normally and the sibling keeps its original grant on the same session");
        }
        finally
        {
            writer.Release();
            before.GetMethod("ReleaseServerOutput")!.Invoke(null, null);
            before.GetMethod("FinishServerOutputCleanup")!.Invoke(null, null);
        }
    }
}
