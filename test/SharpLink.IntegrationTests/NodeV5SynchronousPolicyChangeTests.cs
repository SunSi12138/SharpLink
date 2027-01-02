namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    [Arguments("admission")]
    [Arguments("request")]
    [Arguments("response")]
    public async Task SynchronousPolicyUpdatesRejectCancellationAndStop(string policy)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        await using var node = SharpLinkNode.CreateBuilder().Build();
        await node.StartAsync(ct);
        var change = new PolicyChange(node, policy);
        var initial = change.Stamp;
        var value = change.CurrentValue;
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await caller.CancelAsync();
        await ExpectAsync<OperationCanceledException>(() => change.Update(initial.Revision, 11, caller.Token).AsTask(),
            e => e.CancellationToken == caller.Token);
        await ExpectAsync<OperationCanceledException>(() => change.TryUpdate(initial.Revision, 12, caller.Token).AsTask(),
            e => e.CancellationToken == caller.Token);
        change.CheckCurrent(initial, value);

        await node.StopAsync(TimeSpan.FromSeconds(5), ct);
        await ExpectAsync<RpcChangeException>(() => change.Update(initial.Revision, 13, ct).AsTask(),
            e => e.Code == RpcChangeCode.InvalidState);
        var refused = await change.TryUpdate(initial.Revision, 14, ct);
        Check(!refused.Succeeded && refused.Value == null && refused.Code == RpcChangeCode.InvalidState,
            "A stopped node did not reject the policy update.");
        change.CheckCurrent(initial, value);
    }

    [Test]
    [Arguments("admission")]
    [Arguments("request")]
    [Arguments("response")]
    public async Task SynchronousPolicyUpdatesKeepOneReceiptForCompetingWriters(string policy)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        await using var node = SharpLinkNode.CreateBuilder().Build();
        await node.StartAsync(ct);
        var change = new PolicyChange(node, policy);
        var initial = change.Stamp;
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<ChangeResult<ChangeReceipt>> Compete(int value)
        {
            using var writer = CancellationTokenSource.CreateLinkedTokenSource(ct);
            await start.Task.WaitAsync(ct);
            // The numeric overload must check the original revision inside the commit lock.
            // Cancel after the synchronous decision but before observing its result.
            var pending = change.TryUpdate(initial.Revision, value, writer.Token);
            await writer.CancelAsync();
            return await pending;
        }

        var writers = Task.WhenAll(Compete(21), Compete(22));
        start.SetResult();
        var results = await writers.WaitAsync(ct);
        Check(results.Count(r => r.Succeeded) == 1 &&
            results.Count(r => r.Code == RpcChangeCode.Conflict && r.Value == null) == 1,
            "Two policy writers did not produce one commit and one conflict.");
        var first = results.Single(r => r.Succeeded).Value!;
        var published = initial with { Revision = initial.Revision + 1 };
        var winningValue = results[0].Succeeded ? 21 : 22;
        change.CheckCurrent(published, winningValue);
        change.CheckReceipt(first, published);

        await ExpectAsync<RpcChangeException>(() => change.Update(initial.Revision, 30, ct).AsTask(),
            e => e.Code == RpcChangeCode.Conflict);
        await ExpectAsync<RpcChangeException>(() => policy == "admission"
            ? node.UpdateAdmissionAsync(new(31, 31, 31, 31), initial, ct).AsTask()
            : node.UpdateCompressionAsync(new() { MinimumPayloadBytes = 31 }, initial, policy == "response", ct).AsTask(),
            e => e.Code == RpcChangeCode.Conflict);
        var refused = policy == "admission"
            ? await node.TryUpdateAdmissionAsync(new(32, 32, 32, 32), initial, ct)
            : await node.TryUpdateCompressionAsync(new() { MinimumPayloadBytes = 32 }, initial, policy == "response", ct);
        Check(!refused.Succeeded && refused.Code == RpcChangeCode.Conflict && refused.Value == null,
            "A stale policy stamp overwrote the winner.");
        change.CheckCurrent(published, winningValue);

        using var caller = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var committed = change.Update(published.Revision, 41, caller.Token);
        await caller.CancelAsync();
        var second = await committed;
        var current = published with { Revision = published.Revision + 1 };
        change.CheckCurrent(current, 41);
        change.CheckReceipt(second, current);
        await node.StopAsync(TimeSpan.FromSeconds(5), ct);
        change.CheckCurrent(current, 41);
        change.CheckReceipt(first, published);
        change.CheckReceipt(second, current);
    }

    [Test, MatrixDataSource]
    public async Task SynchronousPolicyUpdatesRecheckInsideTheGateAndDeliverTheWinningReceipt(
        [Matrix("admission", "request", "response")] string policy,
        [Matrix("stop", "compete", "cancel")] string interference,
        [Matrix("implicit", "number", "stamp")] string condition,
        [Matrix(false, true)] bool afterCommit, [Matrix(false, true)] bool useTry)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        await using var node = SharpLinkNode.CreateBuilder().Build();
        await node.StartAsync(ct);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var change = new PolicyChange(node, policy);
        var initial = change.Stamp;
        var value = change.CurrentValue;
        var next = initial with { Revision = initial.Revision + 1 };
        Task? stopping = null;
        ChangeReceipt? competing = null;
        var pending = afterCommit ? WriteAsync() : AtNodeChangeGate(node, WriteAsync, Interrupt);
        if (afterCommit)
        {
            // There is no asynchronous delivery window. Inject the event after
            // the synchronous publication and before reading the ValueTask.
            Check(pending.IsCompletedSuccessfully, "A synchronous policy publication failed.");
            Interrupt();
        }
        if (stopping != null) await stopping.WaitAsync(ct);

        if (afterCommit)
        {
            var result = await pending;
            Check(result.Succeeded && result.Error == null, "Lost the committed policy response.");
            change.CheckCurrent(next, 11);
            change.CheckReceipt(result.Value!, next);
            return;
        }

        if (interference == "cancel")
            await ExpectAsync<OperationCanceledException>(() => pending.AsTask(), e => e.CancellationToken == caller.Token);
        else
        {
            var expected = interference == "stop" ? RpcChangeCode.InvalidState : RpcChangeCode.Conflict;
            if (useTry)
            {
                var refused = await pending;
                Check(refused.Code == expected && refused.Value == null, "The pending policy was not rejected.");
            }
            else await ExpectAsync<RpcChangeException>(() => pending.AsTask(), e => e.Code == expected);
        }
        if (competing == null) change.CheckCurrent(initial, value);
        else
        {
            change.CheckCurrent(next, 22);
            change.CheckReceipt(competing, next);
        }

        async ValueTask<ChangeResult<ChangeReceipt>> WriteAsync()
        {
            var token = caller.Token;
            if (condition != "stamp")
            {
                long? revision = condition == "implicit" ? null : initial.Revision;
                return useTry ? await change.TryUpdate(revision, 11, token) : new(await change.Update(revision, 11, token), null);
            }
            if (policy == "admission")
            {
                var admission = new NodeAdmissionPolicy(11, 11, 11, 11);
                return useTry ? await node.TryUpdateAdmissionAsync(admission, initial, token)
                    : new(await node.UpdateAdmissionAsync(admission, initial, token), null);
            }
            var compression = new SharpLinkCompressionSendPolicy { MinimumPayloadBytes = 11 };
            return useTry ? await node.TryUpdateCompressionAsync(compression, initial, policy == "response", token)
                : new(await node.UpdateCompressionAsync(compression, initial, policy == "response", token), null);
        }

        void Interrupt()
        {
            if (interference == "stop") stopping = node.StopAsync(TimeSpan.Zero, ct);
            else if (interference == "cancel") caller.Cancel();
            else
            {
                var other = change.TryUpdate(initial.Revision, 22, ct);
                Check(other.IsCompletedSuccessfully, "A policy writer tried to block inside the gate.");
                var result = other.Result;
                if (afterCommit) Check(result.Code == RpcChangeCode.Conflict && result.Value == null, "Two commits won.");
                else
                {
                    Check(result.Succeeded, "The competing policy failed to publish.");
                    competing = result.Value;
                }
            }
        }
    }

    private sealed class PolicyChange(SharpLinkNode node, string policy)
    {
        private readonly int _oppositeThreshold = node.SendPolicy(policy != "response").MinimumPayloadBytes;

        internal RpcChangeRevision Stamp => policy == "admission" ? node.AdmissionRevisionStamp : node.CompressionRevisionStamp;
        internal int CurrentValue => policy == "admission" ? Admission(node).MaxCalls :
            node.SendPolicy(policy == "response").MinimumPayloadBytes;

        internal ValueTask<ChangeReceipt> Update(long? revision, int value, CancellationToken ct)
            => policy == "admission"
                ? node.UpdateAdmissionAsync(new(value, value, value, value), revision, ct)
                : node.UpdateCompressionAsync(new() { MinimumPayloadBytes = value }, policy == "response", revision, ct);

        internal ValueTask<ChangeResult<ChangeReceipt>> TryUpdate(long? revision, int value, CancellationToken ct)
            => policy == "admission"
                ? node.TryUpdateAdmissionAsync(new(value, value, value, value), revision, ct)
                : node.TryUpdateCompressionAsync(new() { MinimumPayloadBytes = value }, policy == "response", revision, ct);

        internal void CheckCurrent(RpcChangeRevision expected, int value)
        {
            Check(Stamp == expected && CurrentValue == value && History(node).Count == expected.Revision,
                "A failed write changed the active policy, its revision or its history.");
            if (policy != "admission")
                Check(node.SendPolicy(policy != "response").MinimumPayloadBytes == _oppositeThreshold,
                    "Compression publication also changed the opposite direction.");
        }

        internal void CheckReceipt(ChangeReceipt receipt, RpcChangeRevision expected)
        {
            Check(receipt.OperationId != Guid.Empty && receipt.PublisherEpoch == node.PublisherEpoch &&
                receipt.RevisionStamp == expected && receipt.AffectedContracts.Count == 0 &&
                ReferenceEquals(node.GetChange(receipt.OperationId), receipt) &&
                ReferenceEquals(node.TryGetChange(receipt.OperationId).Value, receipt), "Policy receipt was lost or changed.");
            Check(receipt.Retirement is { ReferencesReleased: true, RemainingCalls: 0, RemainingStreams: 0 } &&
                receipt.Retirement.WhenReleased.IsCompletedSuccessfully, "A policy with no leases did not retire immediately.");
        }

        // These nodes have no other publications. Inspect only after all writers have returned.
        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_policy")]
        private static extern ref NodeAdmissionPolicy Admission(SharpLinkNode node);
        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_history")]
        private static extern ref Queue<ChangeReceipt> History(SharpLinkNode node);
    }
}
