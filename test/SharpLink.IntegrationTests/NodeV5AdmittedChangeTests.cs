namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test, MatrixDataSource]
    public async Task AdmissionChangePreservesTheBusyUnaryAndStreamUntilPhysicalReturn(
        [Matrix("stop", "compete", "cancel")] string race, [Matrix(false, true)] bool published)
    {
        using var journal = new ChangeJournal();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        await using var node = SharpLinkNode.CreateBuilder().Gateway("api").AllowAnonymous("api")
            .UseLimits(new() { MaxCalls = 3 }).Build();
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var counter = new Counter(7)
        {
            Nested = async (value, token) =>
            {
                await resume.Task.WaitAsync(token);
                return value;
            }
        };
        await using var service = await node.CreateServiceAsync<INodeV5Counter>(
            _ => counter, RpcLifetime.Singleton, Expose.On("api"), ct);
        await node.StartAsync(ct);
        var methods = node.ResolveContract(typeof(INodeV5Counter)).Contract.Methods;
        var add = methods.Single(m => m.Name == nameof(INodeV5Counter.Add)).MethodId;
        var count = methods.Single(m => m.Name == nameof(INodeV5Counter.Count)).MethodId;
        var drain = service.Primary.Values.Single().Drain;

        ValueTask<RpcServiceCall<INodeV5Counter>> Acquire(string session, long method)
            => service.AcquireGatewayAsync("api", method, new(session, new SharpLinkAuthenticationContext(session)), ct);

        await using var stream = await Acquire("stream", count);
        await using var reader = stream.Instance.Count(2, ct).GetAsyncEnumerator(ct);
        Check(await reader.MoveNextAsync() && reader.Current == 7, "The stream did not start.");
        await using var unary = await Acquire("unary", add);
        var result = unary.Instance.Add(35, ct).AsTask();
        Check(!result.IsCompleted, "The unary call did not pause.");
        CheckHeld(2, 1);
        var limit = published ? 1 : race == "compete" ? 2 : 3;
        var rejected = 0;
        Task? stop;
        Action verify;
        try
        {
            (stop, verify) = await ChangeWithCallsAsync(node, "admission", race, published, 1, 2, 3, ct);
            Check(!result.IsCompleted && counter.Produced == 1, "The update interrupted an old handler.");
            CheckHeld(2, 1);
            if (stop == null) await ProbeLimitAsync(2, 1);
            else
            {
                journal.Receipt("stopWithdrawal", service.LastChange);
                Check(service.LastChange.Retirement is { RemainingCalls: 2, RemainingStreams: 1, ReferencesReleased: false },
                    "Stop did not retain both calls on the service withdrawal.");
                await ExpectAsync<SharpLinkException>(TryExtraAsync, e => e.Code == SharpLinkErrorCode.Unavailable);
            }
        }
        finally
        {
            journal.Step("resume");
            resume.TrySetResult();
        }

        var unaryResult = await result.WaitAsync(ct);
        journal.Step("unaryResult", unaryResult);
        Check(unaryResult == 42, "The old unary call lost its result.");
        await unary.DisposeAsync();
        CheckHeld(1, 1);
        if (stop == null) await ProbeLimitAsync(1, 1);
        else Check(!stop.IsCompleted && service.LastChange.Retirement is { RemainingCalls: 1, RemainingStreams: 1 },
            "Stop released the stream with the unary call.");
        Check(await reader.MoveNextAsync() && reader.Current == 8 && !await reader.MoveNextAsync(),
            "The admitted stream lost its last item or terminal.");
        await stream.DisposeAsync();
        if (stop == null) await ProbeLimitAsync(0, 0);
        else
        {
            await stop.WaitAsync(ct);
            journal.Receipt("stopReleased", service.LastChange);
            CheckSingleRelease(service.LastChange);
            Check(counter.Released == 1, "Stop did not release the singleton once.");
        }
        Check(node.AdmissionSnapshot == default && drain.Calls == 0 && drain.Streams == 0,
            "The last physical return retained an admission or stream.");
        verify();
        journal.Step("after", new
        {
            node.State,
            drain.Calls,
            drain.Streams,
            counter.Produced,
            counter.Released,
            node.AdmissionSnapshot.Active,
            rejected = node.AdmissionRejections.Node
        });

        void CheckHeld(int active, int streams)
        {
            journal.Step("held", new { drain.Calls, drain.Streams, counter.Released, rejected = node.AdmissionRejections.Node });
            Check(node.AdmissionSnapshot == new NodeAdmissionSnapshot(active, 0, active, 0) &&
                drain.Calls == active && drain.Streams == streams && counter.Released == 0,
                "Business permits, identity partitions and generation leases diverged.");
        }

        async Task TryExtraAsync()
        {
            await using var extra = await Acquire("extra", add);
        }

        // Fill exactly the free slots. If the new limit is already exceeded
        // or met, the first probe must fail even after a partial return.
        async Task ProbeLimitAsync(int active, int streams)
        {
            if (active < limit)
            {
                await using var slot = await Acquire($"slot-{active}", add);
                await ProbeLimitAsync(active + 1, streams);
            }
            else
            {
                await ExpectAsync<SharpLinkException>(TryExtraAsync, e => e.Code == SharpLinkErrorCode.ResourceExhausted &&
                    e.DetailCode == SharpLinkErrorDetails.ResourceExhausted.AdmissionConcurrency);
                Check(node.AdmissionRejections == (default(NodeAdmissionRejections) with { Node = ++rejected }),
                    "The rejected probe was charged to the wrong quota.");
            }
            CheckHeld(active, streams);
        }
    }

    // A uses the numeric direct API and B tries the same revision. Both
    // policies retire immediately, independently of the busy service.
    private static async Task<(Task? Stop, Action Verify)> ChangeWithCallsAsync(SharpLinkNode node, string policy,
        string race, bool published, int candidate, int rival, int original, CancellationToken ct)
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var change = new PolicyChange(node, policy);
        var initial = change.Stamp;
        var journal = ChangeJournal.Current;
        journal?.Stamp("before", initial);
        journal?.Step("busyPolicy", new { change.CurrentValue, candidate, rival });
        Check(initial.Revision == 0 && change.CurrentValue == original, "Unexpected initial policy.");
        var next = initial with { Revision = 1 };
        Task? stop = null;
        ChangeReceipt? winner = null;

        void Interrupt()
        {
            journal?.Step("interrupt", new { race, published });
            if (race == "stop") stop = node.StopAsync(TimeSpan.FromMinutes(1), ct);
            else if (race == "cancel") caller.Cancel();
            else
            {
                var other = change.TryUpdate(initial.Revision, rival, ct);
                Check(other.IsCompletedSuccessfully, "B blocked while holding the publication gate.");
                var result = other.Result;
                journal?.Step("writerB", new { result.Succeeded, result.Code, id = result.Value?.OperationId });
                if (published) Check(!result.Succeeded && result.Code == RpcChangeCode.Conflict && result.Value == null,
                    "The stale writer overwrote A.");
                else
                {
                    Check(result.Succeeded && result.Value != null, "B failed to win the gate.");
                    winner = result.Value;
                }
            }
        }

        ValueTask<ChangeReceipt> Write() => change.Update(initial.Revision, candidate, caller.Token);
        if (published)
        {
            var pending = Write();
            journal?.Stamp("published", change.Stamp);
            Check(pending.IsCompletedSuccessfully && change.Stamp == next && change.CurrentValue == candidate,
                "A had not published before delivery.");
            Interrupt();
            winner = await pending;
            journal?.Receipt("writerA", winner);
        }
        else
        {
            Task Reject() => race == "cancel"
                ? ExpectAsync<OperationCanceledException>(() => Write().AsTask(), e => e.CancellationToken == caller.Token)
                : ExpectAsync<RpcChangeException>(() => Write().AsTask(),
                    e => e.Code == (race == "stop" ? RpcChangeCode.InvalidState : RpcChangeCode.Conflict));
            await AtNodeChangeGate(node, Reject, Interrupt).WaitAsync(ct);
        }

        journal?.Step("decision", new { node.State, caller.IsCancellationRequested });
        Check(stop == null || !stop.IsCompleted && node.State == NodeState.Draining,
            "Graceful stop lost the busy call.");
        Verify();
        return (stop, Verify);

        void Verify()
        {
            // Stop publishes a withdrawal under a different owner.
            var history = SingleChangeManifest.History(node).Where(r => r.RegistrationId == initial.RegistrationId).ToArray();
            journal?.Stamp("verified", change.Stamp);
            journal?.Step("history", new { change.CurrentValue, count = history.Length });
            if (winner != null) journal?.Receipt("winner", winner);
            Check(change.Stamp == (winner == null ? initial : next) &&
                change.CurrentValue == (published ? candidate : race == "compete" ? rival : original) &&
                history.Length == (winner == null ? 0 : 1), "Wrong policy, revision or history during drain.");
            if (winner == null) return;
            Check(ReferenceEquals(history.Single(), winner), "The delivered receipt was not the committed one.");
            change.CheckReceipt(winner, next);
        }
    }
}
