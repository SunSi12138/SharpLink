namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test, MatrixDataSource]
    public async Task InterceptorReplacementKeepsOneSharedRevisionAndRetiresOnlyItsDirection(
        [Matrix(false, true)] bool outbound, [Matrix(false, true)] bool useTry,
        [Matrix("stamp", "number", "implicit")] string condition,
        [Matrix("before", "prepared", "published", "draining")] string phase,
        [Matrix("stop", "same", "opposite", "cancel")] string race)
    {
        using var journal = new ChangeJournal();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var caller = new CancellationTokenSource();
        var ct = guard.Token;
        var accepted = new TaskCompletionSource<PeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pipe = "n5-chain-barrier-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api")
            .OnPeerConnected(peer => { accepted.TrySetResult(peer); return default; }).Build();
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("dial", pipe).AllowAnonymous("dial").Build();
        var counter = new InterceptorCounter();
        await using var service = await server.CreateServiceAsync<INodeV5Counter>(counter, Expose.On("api"), ct);
        await using var reverse = await client.CreateServiceAsync<INodeV5Counter>(new Counter(0), Expose.On("dial"), ct);
        var node = outbound ? client : server;
        var owner = node.InterceptorRevisionStamp.RegistrationId;
        var other = await node.ReplaceInterceptorsAsync(new InterceptorOffer(node, 10).Stages(), !outbound, 0, ct);
        var original = await node.ReplaceInterceptorsAsync(new InterceptorOffer(node, 1).Stages(), outbound, 1, ct);
        var stamp = original.RevisionStamp;
        journal.Receipt("initialOpposite", other);
        journal.Receipt("before", original);
        var history = new List<ChangeReceipt> { other, original };
        CheckInterceptorHistory(node, owner, history);
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var forward = (await client.OpenSessionAsync("dial", ct)).GetProxy<INodeV5Counter>();
        var backward = (await accepted.Task.WaitAsync(ct)).GetProxy<INodeV5Counter>();
        var early = phase is "before" or "prepared";
        var competing = race is "same" or "opposite";
        var stopped = race == "stop";
        // An omitted condition starting after B captures B's *new* revision.
        // Once A starts enumerating it must keep its original revision.
        var follows = phase == "before" && competing && condition == "implicit";
        var candidate = new InterceptorOffer(node, 100);
        var rival = new InterceptorOffer(node, 1000);
        var write = candidate.Write(outbound, useTry, condition, stamp, caller.Token);
        var rivalCondition = condition == "number" ? "number" : "stamp";
        var second = rival.Write(race == "same" ? outbound : !outbound, useTry, rivalCondition, stamp, ct);
        Task? stop = null, waiting = null;
        ChangeReceipt? observed = null, displaced = null;

        async Task InterruptAsync()
        {
            if (!early)
            {
                observed = SingleChangeManifest.History(node).Last();
                history.Add(observed);
                journal.Receipt("published", observed);
                CheckInterceptorStream(observed);
            }
            CheckInterceptorHistory(node, owner, history);
            journal.Step("interrupt", new { phase, race, candidate.Enumerations });
            if (stopped)
            {
                stop = node.StopAsync(early ? TimeSpan.Zero : TimeSpan.FromMinutes(1), ct);
                if (early) await stop;
                else Check(!stop.IsCompleted && node.State == NodeState.Draining, "Stop lost the admitted stream.");
            }
            else if (!competing) caller.Cancel();
            else if (early)
            {
                var winner = await second.PublishAsync();
                journal.Receipt("writerB", winner);
                history.Add(winner);
                if (race == "same") displaced = winner;
                else CheckSingleRelease(winner);
            }
            else
            {
                journal.Step("writerB", new { rivalCondition });
                await second.RejectAsync(RpcChangeCode.Conflict, ct);
                if (rivalCondition == "stamp") Check(rival.Enumerations == 0, "A stale competitor prepared a chain.");
            }
            CheckInterceptorHistory(node, owner, history);
        }

        // Keep reading so the producer gets credit even on a one-item window.
        // HeldInbound blocks before yielding the last item, after admission.
        async Task ReadStreamAsync()
        {
            await using var reader = forward.Count(3, ct).GetAsyncEnumerator(ct);
            Check(await reader.MoveNextAsync() && reader.Current == 8 &&
                await reader.MoveNextAsync() && reader.Current == 9, "The stream missed its original chain.");
            Check(await reader.MoveNextAsync() && reader.Current == 10 && !await reader.MoveNextAsync(),
                "The held stream switched chains or was interrupted before its last item.");
        }

        // Early stop must finish before A is admitted or resumes enumeration.
        var stream = early && stopped ? null : ReadStreamAsync();
        try
        {
            if (stream != null)
            {
                await Task.WhenAny(stream, counter.Entered.Task).WaitAsync(ct);
                journal.Step("streamHeld", new
                {
                    entered = counter.Entered.Task.IsCompletedSuccessfully,
                    stream.IsCompleted,
                    counter.Disposals
                });
                Check(counter.Entered.Task.IsCompletedSuccessfully && !stream.IsCompleted,
                    "The original stream did not reach its lease barrier.");
            }

            if (phase == "before") await InterruptAsync();
            if (early && !follows)
            {
                RpcChangeCode? code = stopped ? RpcChangeCode.InvalidState : competing ? RpcChangeCode.Conflict : null;
                Task Reject() => write.RejectAsync(code, caller.Token);
                if (phase == "prepared") await candidate.AtEnumerationAsync(Reject, InterruptAsync, ct);
                else await Reject();
                if (phase == "before" && (race == "cancel" || competing && condition == "stamp"))
                    Check(candidate.Enumerations == 0, "Pre-cancellation or a stale stamp reached the iterator.");
            }
            else
            {
                var receipt = await write.PublishAsync(phase == "published" ? InterruptAsync : null);
                journal.Receipt("writerA", receipt);
                if (phase == "draining")
                {
                    waiting = receipt.Retirement.WaitAsync(ct);
                    journal.Step("waiting", new { waiting.IsCompleted });
                    Check(await forward.Add(3, ct) == 103 && !waiting.IsCompleted,
                        "The new chain was not active alongside the displaced stream.");
                    await InterruptAsync();
                }
                if (follows) history.Add(receipt);
                else Check(ReferenceEquals(receipt, observed), "A committed replacement returned the wrong receipt.");
                if (displaced == null) displaced = receipt;
                else CheckSingleRelease(receipt);
            }

            journal.Stamp("settled", node.InterceptorRevisionStamp);
            journal.Step("attempts", new
            {
                a = candidate.Enumerations,
                b = rival.Enumerations,
                caller.IsCancellationRequested,
                node.State
            });
            Check(caller.IsCancellationRequested == (race == "cancel"), "The caller saw the wrong cancellation.");
            CheckInterceptorHistory(node, owner, history);
            if (!stopped)
            {
                var delta = !early || follows ? 100 : race == "same" ? 1000 : 1;
                var reverseDelta = early && race == "opposite" ? 1000 : 10;
                Check(await forward.Add(3, ct) == 3 + delta && await backward.Add(4, ct) == 4 + reverseDelta,
                    "A new call selected the wrong direction or a rejected interceptor.");
            }
            if (displaced != null)
            {
                CheckInterceptorStream(displaced);
                await CancelChangeObserversAsync(displaced.Retirement, ct);
                journal.Receipt("observersCancelled", displaced);
                CheckInterceptorStream(displaced);
                Check(stop?.IsCompleted != true && waiting?.IsCompleted != true,
                    "An observer cancelled the physical drain.");
            }
            Check(counter.Disposals == 0, "An active stream was disposed before release.");
        }
        finally
        {
            if (stream != null) journal.Step("releaseStream", new { counter.Disposals });
            counter.Release.TrySetResult();
            if (stream != null) await stream.WaitAsync(ct);
        }

        if (waiting != null) await waiting;
        if (displaced != null)
        {
            await displaced.Retirement.WaitAsync(ct);
            journal.Receipt("released", displaced);
            Check(await displaced.Retirement.DrainAsync(TimeSpan.Zero, ct), "A second observer missed release.");
        }
        if (stop != null) await stop;
        await node.DisposeAsync().AsTask().WaitAsync(ct);
        Check(node.State == NodeState.Stopped && counter.Disposals == (stream == null ? 0 : 1),
            "Interceptor shutdown lost or duplicated stream cleanup.");
        CheckInterceptorHistory(node, owner, history);
        foreach (var receipt in history) CheckSingleRelease(receipt);
        journal.Step("cleanup", new { counter.Disposals, node.State, history.Count });
        journal.Stamp("after", node.InterceptorRevisionStamp);
    }
}
