namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    public async Task ServiceChangeConditionsRejectForeignEpochsAndRecreatedOwnersAtTheSameNumber()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        static SharpLinkNode Build() => SharpLinkNode.CreateBuilder().Gateway("api").AllowAnonymous("api").Build();
        await using var a = Build();
        await using var b = Build();
        var exposure = Expose.On("api");
        await using var first = await a.CreateServiceAsync<INodeV5Counter>(new Counter(1), exposure, ct);
        await using var service = await b.CreateServiceAsync<INodeV5Counter>(new Counter(2), exposure, ct);
        var initial = service.LastChange;
        var stamp = service.RevisionStamp;
        Check(stamp == initial.RevisionStamp && stamp.Revision == first.Revision && stamp.PublisherEpoch == b.PublisherEpoch &&
            stamp.RegistrationId == service.RegistrationId, "The initial stamp did not identify its publication.");
        foreach (var invalid in new[] { first.RevisionStamp, stamp with { PublisherEpoch = a.PublisherEpoch },
                     stamp with { RegistrationId = first.RegistrationId }, stamp with { Revision = stamp.Revision + 1 }, default })
        {
            var refused = await service.TryReplaceServiceAsync(new Counter(3), expectedChange: invalid, cancellationToken: ct);
            await ExpectAsync<RpcChangeException>(() => service.StageServiceAsync(new Counter(4), invalid, ct).AsTask(),
                e => e.Code == RpcChangeCode.Conflict);
            Check(refused.Code == RpcChangeCode.Conflict && refused.Value == null && service.LastChange == initial &&
                service.RevisionStamp == stamp, "A foreign condition changed the service.");
        }
        await ExpectAsync<RpcChangeException>(() => service.RemoveServiceAsync(expectedChange: default).AsTask(),
            e => e.Code == RpcChangeCode.Conflict);
        var cancelled = new CancellationToken(true);
        await ExpectAsync<OperationCanceledException>(() => service.TryRemoveServiceAsync(first.RevisionStamp, cancelled).AsTask(),
            e => e.CancellationToken == cancelled);

        var receipt = await service.ReplaceServiceAsync(_ => new Counter(5), RpcLifetime.Call, stamp, ct);
        Check(service.RevisionStamp == receipt.RevisionStamp && initial.RevisionStamp == stamp &&
            (await service.TryRemoveServiceAsync(stamp, ct)).Code == RpcChangeCode.Conflict,
            "A historical receipt followed the current revision.");
        await ExpectAsync<ArgumentNullException>(() => service.TryReplaceServiceAsync(instance: null!, expectedChange: stamp).AsTask(),
            e => e.ParamName == "instance");
        await ExpectAsync<OperationCanceledException>(() => service.TryReplaceServiceAsync(instance: null!,
            expectedChange: stamp, cancellationToken: cancelled).AsTask(), e => e.CancellationToken == cancelled);
        await ExpectAsync<ArgumentOutOfRangeException>(() => service.StageServiceAsync(_ => new Counter(6),
            (RpcLifetime)(-1), stamp, ct).AsTask(), e => e.ParamName == "lifetime");
        var removed = await service.RemoveServiceAsync(receipt.RevisionStamp, ct);
        await using var next = await b.CreateServiceAsync<INodeV5Counter>(new Counter(6), exposure, ct);
        Check(next.Revision == stamp.Revision && (await next.TryRemoveServiceAsync(stamp, ct)).Code == RpcChangeCode.Conflict &&
            (await service.TryRemoveServiceAsync(removed.RevisionStamp, ct)).Value == removed, "Withdrawal crossed owners.");
        // Old positional default and named numeric calls remain local to the receiver.
        var changed = await next.ReplaceServiceAsync(new Counter(7), default, ct);
        await next.RemoveServiceAsync(expectedRevision: changed.Revision, cancellationToken: ct);
    }

    [Test]
    public async Task RolloutChangeConditionsFollowTheOwnerOnlyWhileTheCandidateIsActive()
    {
        await using var node = SharpLinkNode.CreateBuilder().Gateway("api").AllowAnonymous("api").Build();
        await using var service = await node.CreateServiceAsync<INodeV5Counter>(new Counter(1), Expose.On("api"));
        var staged = await service.TryStageServiceAsync(_ => new Counter(2), RpcLifetime.Call, service.RevisionStamp);
        var rollout = staged.Value!;
        var original = rollout.RevisionStamp;
        var foreign = original with { PublisherEpoch = Guid.NewGuid() };
        Check(original == service.RevisionStamp && (await rollout.TrySetWeightAsync(40, foreign)).Code == RpcChangeCode.Conflict &&
            (await rollout.TryUpdateHealthAsync(new(), foreign)).Code == RpcChangeCode.Conflict &&
            (await rollout.TryPromoteAsync(foreign)).Code == RpcChangeCode.Conflict &&
            (await rollout.TryDiscardAsync(foreign)).Code == RpcChangeCode.Conflict, "Rollout accepted another publisher.");
        await ExpectAsync<ArgumentOutOfRangeException>(() => rollout.TrySetWeightAsync(101, original).AsTask(), _ => true);
        var weighted = await rollout.SetWeightAsync(40, original);
        await ExpectAsync<ArgumentOutOfRangeException>(() => rollout.TrySetWeightAsync(101, original.Revision).AsTask(),
            e => e.ParamName == "percent");
        await ExpectAsync<ArgumentOutOfRangeException>(() => rollout.TrySetWeightAsync(101, original).AsTask(),
            e => e.ParamName == "percent");
        await ExpectAsync<ArgumentOutOfRangeException>(() => rollout.UpdateHealthAsync(new(0), original, new(true)).AsTask(),
            e => e.ParamName == "policy");
        var policy = await rollout.UpdateHealthAsync(new(), weighted.RevisionStamp);
        var promoted = await rollout.PromoteAsync(policy.RevisionStamp);
        var next = await service.StageServiceAsync(new Counter(3), promoted.RevisionStamp);
        Check(rollout.RevisionStamp == policy.RevisionStamp && next.RevisionStamp == service.RevisionStamp &&
            (await rollout.TryDiscardAsync(next.RevisionStamp)).Code == RpcChangeCode.Conflict,
            "A completed rollout acquired a later candidate.");
        await next.DiscardAsync(next.RevisionStamp);
    }

    [Test, NotInParallel]
    public async Task GroupChangeConditionsApplyToWholeAndPartialReplacements()
    {
        using var load = new ModuleLoadContext();
        load.LoadFixture("AotContracts");
        var assembly = load.LoadFixture("AotServices");
        await using var node = SharpLinkNode.CreateBuilder().Gateway("api").AllowAnonymous("api").Build();
        await using var group = await node.CreateServiceAsync(assembly, Expose.On("api"));
        var other = group.RevisionStamp with { RegistrationId = Guid.NewGuid() };
        Check((await group.TryReplaceServiceAsync(assembly, other)).Code == RpcChangeCode.Conflict &&
            (await group.TryStageServiceAsync(assembly, other)).Code == RpcChangeCode.Conflict &&
            (await group.TryReplaceServiceAsync<INodeV5Counter>(new Counter(1), other)).Code == RpcChangeCode.Conflict &&
            (await group.TryReplaceServiceAsync<INodeV5Counter>(new Counter(1), group.RevisionStamp)).Code == RpcChangeCode.NotFound,
            "The group lost its revision or contract check.");
        var change = await group.ReplaceServiceAsync(assembly, group.RevisionStamp);
        var rollout = await group.StageServiceAsync(assembly, change.RevisionStamp);
        await rollout.DiscardAsync(group.RevisionStamp);
    }

    [Test]
    public async Task FirstPolicyWritesCheckTheirDomainAndRecheckTheRevisionAfterEnumeration()
    {
        await using var node = SharpLinkNode.CreateBuilder().Build();
        var admission = node.AdmissionRevisionStamp;
        var compression = node.CompressionRevisionStamp;
        var pipeline = node.InterceptorRevisionStamp;
        var policy = new NodeAdmissionPolicy(4, 4, 4, 4);
        Check(admission.Revision == 0 && compression.Revision == 0 && pipeline.Revision == 0 &&
            (await node.TryUpdateAdmissionAsync(policy, compression)).Code == RpcChangeCode.Conflict &&
            (await node.TryUpdateCompressionAsync(new(), pipeline)).Code == RpcChangeCode.Conflict &&
            (await node.TryReplaceInterceptorsAsync([], admission)).Code == RpcChangeCode.Conflict,
            "The first policy write accepted a different domain.");
        var limit = await node.UpdateAdmissionAsync(policy, admission);
        var response = await node.UpdateCompressionAsync(new(), responses: true, expectedChange: compression);
        Check(limit.RevisionStamp == node.AdmissionRevisionStamp && response.RevisionStamp == node.CompressionRevisionStamp &&
            (await node.TryUpdateCompressionAsync(new(), compression)).Code == RpcChangeCode.Conflict,
            "Directional compression did not share the expected revision.");

        ValueTask<ChangeReceipt>? winner = null;
        IEnumerable<SharpLinkInterceptorRegistration> Interleaved()
        {
            winner = node.ReplaceInterceptorsAsync([], pipeline, outbound: true);
            yield break;
        }
        await ExpectAsync<ArgumentOutOfRangeException>(() => node.TryUpdateAdmissionAsync(policy with { MaxCalls = 0 },
            admission).AsTask(), e => e.ParamName == nameof(NodeAdmissionPolicy));
        await ExpectAsync<ArgumentOutOfRangeException>(() => node.TryUpdateCompressionAsync(new() { MinimumSavingsRatio = 2 },
            compression).AsTask(), e => e.ParamName == "minimumSavingsRatio");
        await ExpectAsync<ArgumentNullException>(() => node.TryReplaceInterceptorsAsync(null!, admission).AsTask(),
            e => e.ParamName == "registrations");
        Check((await node.TryReplaceInterceptorsAsync(Interleaved(), admission)).Code == RpcChangeCode.Conflict &&
            winner == null, "A foreign condition enumerated interceptors.");
        var refused = await node.TryReplaceInterceptorsAsync(Interleaved(), pipeline);
        var published = await winner!.Value;
        Check(refused.Code == RpcChangeCode.Conflict && published.RevisionStamp == node.InterceptorRevisionStamp &&
            published.Revision == 1, "The outer write recaptured the intervening revision.");
    }

    [Test]
    public async Task TargetChangeConditionsKeepLocalAndResolverRevisionsIndependent()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var timeout = Timeout.InfiniteTimeSpan;
        await using var node = SharpLinkNode.CreateBuilder().Build();
        await node.StartAsync(ct);
        await using var target = await node.CreateTargetAsync("one", new([]), ct);
        await using var other = await node.CreateTargetAsync("two", new([]), ct);
        var foreign = other.RevisionStamp;
        var initial = target.RevisionStamp;
        int calls = 0;
        ValueTask<NodeTargetResolution> Resolve(CancellationToken token)
        {
            Check(!NodeChangeGate(node).IsHeldByCurrentThread, "The target resolver ran under the node gate.");
            Interlocked.Increment(ref calls);
            return new(new NodeTargetResolution(100, new([])));
        }
        await ExpectAsync<ArgumentOutOfRangeException>(() => target.TryRefreshAsync(Resolve, TimeSpan.Zero, foreign, new(true)).AsTask(),
            e => e.ParamName == "timeout");
        await ExpectAsync<ArgumentOutOfRangeException>(() => target.ReplaceAsync(new([]), TimeSpan.Zero, foreign, ct).AsTask(),
            e => e.ParamName == "timeout");
        Check((await target.TryRefreshAsync(Resolve, timeout, foreign, ct)).Code == RpcChangeCode.Conflict &&
            (await target.TryReplaceAsync(new([]), timeout, foreign, ct)).Code == RpcChangeCode.Conflict &&
            (await target.TryRemoveAsync(foreign, ct)).Code == RpcChangeCode.Conflict && calls == 0,
            "A foreign target condition reached preparation.");
        var wrongEpoch = initial with { PublisherEpoch = Guid.NewGuid() };
        await ExpectAsync<RpcChangeException>(() => target.RefreshAsync(Resolve, timeout, wrongEpoch, ct).AsTask(),
            e => e.Code == RpcChangeCode.Conflict);
        Check((await target.TryRefreshAsync(Resolve, timeout, wrongEpoch, ct)).Code == RpcChangeCode.Conflict &&
            calls == 0 && target.RevisionStamp == initial, "A different publisher's stamp reached the resolver.");
        var applied = await target.RefreshAsync(Resolve, timeout, initial, ct);
        var current = target.RevisionStamp;
        Check(applied?.RevisionStamp == current && current.Revision == 2 && calls == 1,
            "The first refresh did not resolve and publish exactly once.");
        Check(await target.RefreshAsync(Resolve, timeout, current, ct) == null && calls == 2 &&
            target.RevisionStamp == current, "Refresh did not ignore the stale resolution.");
        Check((await target.TryRefreshAsync(Resolve, timeout, current, ct)).Code == RpcChangeCode.Conflict &&
            calls == 3 && target.RevisionStamp == current, "TryRefresh did not reject the stale resolution.");
        var failure = new RpcChangeException(RpcChangeCode.Conflict, "From resolver");
        await ExpectAsync<RpcChangeException>(() => target.TryRefreshAsync(_ => throw failure, timeout, current, ct).AsTask(),
            e => ReferenceEquals(e, failure));
        var replaced = await target.ReplaceAsync(new([]), timeout, current, ct);
        var removed = await target.RemoveAsync(replaced.RevisionStamp, ct);
        Check(removed.RevisionStamp == target.RevisionStamp && (await target.TryRemoveAsync(removed.RevisionStamp, ct)).Value == removed,
            "Repeated target withdrawal lost its original receipt.");
    }
}
