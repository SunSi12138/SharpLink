namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test, MatrixDataSource]
    public async Task TargetPoolChangeRetainsTheSubmittedStreamAndCancelledHandshakeUntilBothExit(
        [Matrix("replaceStamp", "refreshStamp", "removeStamp", "replaceNumber", "removeNumber",
            "replaceImplicit", "refreshImplicit", "removeImplicit")] string operation,
        [Matrix("stop", "writer", "cancel")] string race, [Matrix(false, true)] bool useTry)
    {
        using var journal = new ChangeJournal();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pipe = "n5-pool-change-" + Guid.NewGuid().ToString("N");
        // Hold only the stream. A misrouted unary probe would return 30 immediately.
        var counter = new InterceptorCounter();
        var handshake = new RejectedHandshake(failCleanup: false);
        await using var oldServer = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api").Build();
        await using var oldService = await oldServer.CreateServiceAsync<INodeV5Counter>(counter, Expose.On("api"), ct);
        await using var nextServer = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe + "b").AllowAnonymous("api").Build();
        await using var nextService = await nextServer.CreateServiceAsync<INodeV5Counter>(new Counter(12), Expose.On("api"), ct);
        var node = SharpLinkNode.CreateBuilder().DialPipe("old", pipe).DialPipe("next", pipe + "b")
            .Dial("pending", () => new SingleConnectionClientFactory(handshake)).AllowAnonymous("old", "next", "pending")
            .UseLimits(new() { MaxSessions = 3, MaxTargetSurgeSessions = 1, HandshakeTimeout = TimeSpan.FromMinutes(1) })
            .Build();
        await using var nodeCleanup = new ChangeCleanup(node);
        await Task.WhenAll(oldServer.StartAsync(ct), nextServer.StartAsync(ct), node.StartAsync(ct));
        var target = await node.CreateTargetAsync("owner", new(["old", "pending"]), ct);
        await using var targetCleanup = new ChangeCleanup(target);
        var stamp = target.RevisionStamp;
        journal.Stamp("before", stamp);
        var published = stamp with { Revision = 2 };
        var publication = new TargetPublication(target, stamp, operation, useTry, caller.Token);
        var options = new NodeTargetOptions(["next"]) { RequiredContracts = [typeof(INodeV5Counter)] };
        Task? stream = null;
        try
        {
            await handshake.Entered.Task.WaitAsync(ct);
            journal.Step("handshakeEntered");
            await target.WaitForReadyAsync(Timeout.InfiniteTimeSpan, ct);
            var old = node.Peers.Sessions.Single();
            var proxy = target.GetProxy<INodeV5Counter>();
            stream = ReadOldStreamAsync(proxy, counter, ct);
            if (await Task.WhenAny(stream, counter.Entered.Task).WaitAsync(ct) == stream) await stream;
            Check(!stream.IsCompleted && target.Statistics is { ActiveDials: 1, Selections: 1 } &&
                !handshake.Closing.Task.IsCompleted, "The old pool did not own both the stream and the handshake.");
            journal.Step("oldPool", new { stream.IsCompleted, target.Statistics.ActiveDials, target.Statistics.Selections });

            var receipt = await publication.Write(options, Timeout.InfiniteTimeSpan).PublishAsync();
            journal.Receipt("published", receipt);
            CheckTargetReceipt(node, receipt, published);
            Check(target.RevisionStamp == published && node.TryGetTarget(target.Name, out _) != publication.Removes,
                "The receipt and target directory disagree.");
            // Only retirement cancels authentication. Its transport is now in
            // DisposeAsync and still consumes a connection, but no dial permit.
            await handshake.Closing.Task.WaitAsync(ct);
            journal.Step("handshakeClosing", handshake.Disposals);
            while (old.State == PeerSessionState.Active) await Task.Delay(1, ct);
            Check(old.State == PeerSessionState.Draining && !stream.IsCompleted &&
                target.Statistics is { ActiveDials: 0, DrainingSessions: 1, DrainedSessions: 0 } &&
                receipt.Retirement is { RemainingCalls: 1, RemainingStreams: 1, ReferencesReleased: false } &&
                !receipt.Retirement.WhenReleased.IsCompleted, "The interruption missed the physical drain.");

            // Reuse the name on removal. The stale proxy must stay withdrawn
            // even though its successor starts at the original numeric revision.
            await using var reused = publication.Removes ? await node.CreateTargetAsync(target.Name, options, ct) : null;
            var current = reused ?? target;
            await current.WaitForReadyAsync(Timeout.InfiniteTimeSpan, ct);
            var live = reused?.GetProxy<INodeV5Counter>() ?? proxy;
            var active = current.RevisionStamp;
            journal.Stamp("active", active);
            Check(active == (reused == null ? published : stamp with { RegistrationId = reused.RegistrationId }) &&
                (reused == null || active.RegistrationId != stamp.RegistrationId) && await live.Add(30, ct) == 42,
                "A new submission missed the published pool.");
            await RefuseExtraSessionAsync();

            Task? stop = null;
            journal.Drain("held", receipt.Retirement);
            journal.Step("interrupt", new
            {
                race,
                old.State,
                stream.IsCompleted,
                target.Statistics.DrainingSessions,
                target.Statistics.ActiveDials,
                node.RegisteredSessionCount
            });
            if (race == "stop")
            {
                stop = node.StopAsync(TimeSpan.FromMinutes(1), ct);
                var withdrawn = active with { Revision = active.Revision + 1 };
                var withdrawal = await current.RemoveAsync(withdrawn, ct);
                journal.Receipt("withdrawal", withdrawal);
                CheckTargetReceipt(node, withdrawal, withdrawn);
                Check(withdrawal.OperationId != receipt.OperationId && !node.TryGetTarget(target.Name, out _),
                    "Shutdown rewrote the first publication.");
                await withdrawal.Retirement.WaitAsync(ct);
                journal.Drain("withdrawalReleased", withdrawal.Retirement);
            }
            else if (race == "cancel") await caller.CancelAsync();
            else
            {
                var oldOwner = await target.TryRemoveAsync(stamp, ct);
                journal.Step("writerBRemove", new { oldOwner.Succeeded, oldOwner.Code });
                Check(oldOwner.Code == RpcChangeCode.Conflict && !oldOwner.Succeeded && oldOwner.Value == null,
                    "An outdated withdrawal replaced the original owner's receipt.");
                var rival = await current.TryRefreshAsync(_ => throw new InvalidOperationException("Stale resolver ran."),
                    Timeout.InfiniteTimeSpan, stamp, ct);
                journal.Step("writerBRefresh", new { rival.Succeeded, rival.Code });
                Check(rival.Code == RpcChangeCode.Conflict && !rival.Succeeded && rival.Value == null,
                    "The original stamp changed the new pool.");
            }

            CheckTargetReceipt(node, receipt, published);
            await CancelChangeObserversAsync(receipt.Retirement, ct);
            if (publication.Removes || stop != null)
                await ExpectAsync<SharpLinkException>(() => proxy.Add(30, ct).AsTask(), e => e.Code == SharpLinkErrorCode.Unavailable);
            if (stop == null) Check(await live.Add(30, ct) == 42, "The interruption redirected new work.");
            Check(!stream.IsCompleted && counter.Disposals == 0 && !old.Completion.IsCompleted &&
                !receipt.Retirement.WhenReleased.IsCompleted && stop?.IsCompleted != true,
                "The interruption abandoned the admitted stream.");

            journal.Step("releaseStream", new
            {
                caller.IsCancellationRequested,
                counter.Disposals,
                stream.IsCompleted,
                stopCompleted = stop?.IsCompleted
            });
            journal.Drain("beforeStreamExit", receipt.Retirement);
            counter.Release.SetResult();
            await stream.WaitAsync(ct);
            await old.Completion.WaitAsync(ct);
            journal.Step("streamExited", new { old.State, counter.Disposals, node.RegisteredSessionCount });
            Check(counter.Disposals == 1 && node.RegisteredSessionCount == (stop == null ? 1 : 0),
                "The completed stream did not release exactly its own session.");

            // Refill just the stream's slot. The final slot must remain charged
            // even though no old session or handshake appears in the directory.
            await using var refill = stop == null ? await node.OpenSessionAsync("next", ct) : null;
            if (stop == null) await RefuseExtraSessionAsync();
            Check(receipt.Retirement is { RemainingCalls: 0, RemainingStreams: 0, ReferencesReleased: false } &&
                !receipt.Retirement.WhenReleased.IsCompleted && stop?.IsCompleted != true &&
                handshake.Disposals == 1, "Closing the old peer released the blocked transport.");
            journal.Drain("streamReleased", receipt.Retirement);
            journal.Step("releaseHandshake", new { handshake.Disposals, node.RegisteredSessionCount });
            handshake.Release.SetResult();
            await receipt.Retirement.WaitAsync(ct);
            if (stop != null) await stop.WaitAsync(ct);
            else
            {
                await using var recovered = await node.OpenSessionAsync("next", ct);
                journal.Step("refilled", node.RegisteredSessionCount);
                Check(node.RegisteredSessionCount == 3 && node.GetTarget(target.Name) == current &&
                    current.RevisionStamp == active && await live.Add(30, ct) == 42,
                    "Physical cleanup leaked capacity or changed the live route.");
            }

            CheckTargetReceipt(node, receipt, published);
            journal.Drain("released", receipt.Retirement);
            journal.Stamp("current", current.RevisionStamp);
            var stats = target.Statistics;
            journal.Step("pool", new
            {
                stats.ActiveDials,
                stats.DrainingSessions,
                stats.DrainedSessions,
                stats.Selections,
                currentSelections = current.Statistics.Selections,
                target.SourceRevision,
                publication.Resolutions,
                node.State,
                node.RegisteredSessionCount,
                rejected = node.AdmissionRejections.Session,
                handshake.Disposals
            });
            var probes = stop == null ? 3 : 1;
            Check(current.Statistics.Selections == probes + (reused == null ? 1 : 0) &&
                (reused == null || target.Statistics.Selections == 1) &&
                node.AdmissionRejections.Session == (stop == null ? 2 : 1),
                "Rejected calls, capacity probes or name reuse changed the selection counts.");
            var stoppedOwner = stop != null && reused == null;
            Check(receipt.Retirement is { RemainingCalls: 0, RemainingStreams: 0, ReferencesReleased: true } && handshake.Disposals == 1 &&
                target.Statistics is { ActiveDials: 0, DrainingSessions: 0 } &&
                target.Statistics.DrainedSessions == (stoppedOwner ? 2 : 1) &&
                target.Revision == (stoppedOwner ? 3 : 2) && target.SourceRevision == (publication.Refreshes ? 42 : -1) &&
                (stop == null || node.State == NodeState.Stopped && node.RegisteredSessionCount == 0),
                "The last physical release changed a revision or left a worker behind.");
            if (publication.Removes)
                Check(ReferenceEquals(await target.RemoveAsync(published, ct), receipt), "Name reuse lost the old receipt.");
            journal.Stamp("after", target.RevisionStamp);
        }
        finally
        {
            counter.Release.TrySetResult();
            handshake.Reject.TrySetResult();
            handshake.Release.TrySetResult();
            if (stream != null) await stream.WaitAsync(ct);
        }

        Task RefuseExtraSessionAsync() => ExpectAsync<SharpLinkException>(() => node.OpenSessionAsync("next", ct),
            e => e.Code == SharpLinkErrorCode.ResourceExhausted);
    }

    [Test]
    public async Task TargetGraceCancelsOnlySubmittedAttemptsAndJoinsUploadAfterDisconnect()
    {
        using var journal = new ChangeJournal();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var unary = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var direct = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var upload = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async IAsyncEnumerable<int> HoldInput([EnumeratorCancellation] CancellationToken token = default)
        {
            using var registration = token.Register(() => cancelled.TrySetResult());
            upload.SetResult(token);
            try
            {
                await release.Task.WaitAsync(ct);
                token.ThrowIfCancellationRequested();
                yield return 1;
            }
            finally { exited.SetResult(); }
        }

        var oldCounter = new Counter(0)
        {
            Nested = async (value, token) =>
            {
                (value == 1 ? unary : direct).SetResult(token);
                await finish.Task.WaitAsync(ct);
                return value;
            }
        };
        var pipe = "n5-target-grace-" + Guid.NewGuid().ToString("N");
        await using var oldServer = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api").Build();
        await using var oldService = await oldServer.CreateServiceAsync<INodeV5Counter>(oldCounter, Expose.On("api"), ct);
        await using var nextServer = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe + "b").AllowAnonymous("api").Build();
        await using var nextService = await nextServer.CreateServiceAsync<INodeV5Counter>(new Counter(12), Expose.On("api"), ct);
        var node = SharpLinkNode.CreateBuilder().DialPipe("old", pipe).DialPipe("next", pipe + "b")
            .AllowAnonymous("old", "next").Build();
        await using var cleanup = new ChangeCleanup(node);
        await Task.WhenAll(oldServer.StartAsync(ct), nextServer.StartAsync(ct), node.StartAsync(ct));
        var target = await node.CreateTargetAsync("owner", new(["old"]), ct);
        await using var targetCleanup = new ChangeCleanup(target);
        await target.WaitForReadyAsync(Timeout.InfiniteTimeSpan, ct);
        var session = node.Peers.Sessions.Single();
        journal.Stamp("before", target.RevisionStamp);
        var proxy = target.GetProxy<INodeV5Counter>();
        try
        {
            var first = proxy.Add(1, ct).AsTask();
            var second = session.GetProxy<INodeV5Counter>().Add(2, ct).AsTask();
            var pending = proxy.Sum(HoldInput(), AsyncEnumerable.Empty<int>(), ct).AsTask();
            var input = await upload.Task.WaitAsync(ct);
            var fixedCall = await direct.Task.WaitAsync(ct);
            var targetCall = await unary.Task.WaitAsync(ct);
            journal.Step("submitted", new { first = first.Status, second = second.Status, upload = pending.Status });
            var receipt = await target.ReplaceAsync(new(["next"]), Timeout.InfiniteTimeSpan, cancellationToken: ct);
            var drain = receipt.Retirement;
            journal.Receipt("published", receipt);
            await CancelChangeObserversAsync(drain, ct);
            Check(drain is { RemainingCalls: 2, RemainingStreams: 1, ReferencesReleased: false } &&
                !targetCall.IsCancellationRequested && !fixedCall.IsCancellationRequested && !input.IsCancellationRequested &&
                !first.IsCompleted && !second.IsCompleted && !pending.IsCompleted,
                "The old target counted a fixed call or observer cancellation reached submitted work.");

            journal.Drain("held", drain);
            journal.Step("interrupt", "zeroGrace");
            Check(!await drain.DrainAsync(TimeSpan.Zero, ct) && !await drain.DrainAsync(TimeSpan.Zero, ct),
                "Grace expiry released a live producer.");
            await cancelled.Task.WaitAsync(ct);
            journal.Step("uploadCancelled", input.IsCancellationRequested);
            await ExpectAsync<OperationCanceledException>(() => first.WaitAsync(ct), _ => !ct.IsCancellationRequested);
            await ExpectAsync<OperationCanceledException>(() => pending.WaitAsync(ct), _ => !ct.IsCancellationRequested);
            while (!targetCall.IsCancellationRequested || drain.RemainingCalls != 1) await Task.Delay(1, ct);
            Check(input.IsCancellationRequested && !fixedCall.IsCancellationRequested && !second.IsCompleted &&
                !ct.IsCancellationRequested && await proxy.Add(30, ct) == 42,
                "The cancellation missed the old pool or escaped into the caller, fixed session or replacement.");
            journal.Drain("cancelObserved", drain);
            journal.Step("calls", new
            {
                submittedCancelled = targetCall.IsCancellationRequested,
                fixedCancelled = fixedCall.IsCancellationRequested,
                callerCancelled = ct.IsCancellationRequested
            });
            finish.SetResult();
            Check(await second.WaitAsync(ct) == 2, "The fixed call could not finish on the draining session.");

            // A closed session joins inbound handlers, but an outgoing producer
            // may still be in application code. Its original target owns that tail.
            await session.DisposeAsync().AsTask().WaitAsync(ct);
            while (target.Statistics.DrainedSessions == 0) await Task.Delay(1, ct);
            Check(drain is { RemainingCalls: 1, RemainingStreams: 1, ReferencesReleased: false } &&
                !drain.WhenReleased.IsCompleted && !exited.Task.IsCompleted, "Disconnect abandoned the producer.");
            journal.Drain("disconnected", drain);
            journal.Step("releaseProducer", new { session.State, target.Statistics.DrainedSessions, exited.Task.IsCompleted });
            release.SetResult();
            await drain.WaitAsync(ct);
            Check(exited.Task.IsCompletedSuccessfully && drain is { RemainingCalls: 0, RemainingStreams: 0, ReferencesReleased: true } &&
                await drain.DrainAsync(TimeSpan.Zero, ct) && await proxy.Add(30, ct) == 42,
                "The last producer did not release exactly its original target.");
            journal.Drain("released", drain);
            journal.Step("producerExited", exited.Task.IsCompletedSuccessfully);
            journal.Stamp("after", target.RevisionStamp);
        }
        finally
        {
            finish.TrySetResult();
            release.TrySetResult();
        }
    }

    private static async Task ReadOldStreamAsync(INodeV5Counter proxy, InterceptorCounter counter, CancellationToken ct)
    {
        await using var items = proxy.Count(3, ct).GetAsyncEnumerator(ct);
        Check(await items.MoveNextAsync() && items.Current == 7 && await items.MoveNextAsync() && items.Current == 8,
            "The original stream started on the wrong endpoint.");
        Check(await items.MoveNextAsync() && items.Current == 9 && counter.Release.Task.IsCompletedSuccessfully &&
            !await items.MoveNextAsync(), "The old stream migrated or failed to finish on its original session.");
    }
}
