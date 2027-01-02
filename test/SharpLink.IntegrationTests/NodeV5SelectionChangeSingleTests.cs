namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test, MatrixDataSource]
    public async Task ImplicitServiceWriteFollowsReplacementOnTheSameOwner(
        [Matrix("instance", "factory", "remove")] string operation, [Matrix(false, true)] bool useTry)
    {
        using var journal = new ChangeJournal();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var manifest = new SingleChangeManifest();
        await using var node = manifest.Build();
        await node.StartAsync(ct);
        var first = new Counter(1);
        var middle = new SingleOffer(node, true, 2);
        var last = new SingleOffer(node, operation == "factory", 3);
        await using var owner = await node.CreateServiceAsync<INodeV5Counter>(_ => first,
            RpcLifetime.Singleton, Expose.On("api"), ct);
        var initial = owner.LastChange;
        var stamp = initial.RevisionStamp;
        var assets = owner.Primary[manifest.Contract].Assets;
        await using var original = await owner.AcquireGatewayAsync("api", manifest.Add, new("one", null), ct);

        // Construct A's delegate now, but do not enter the public API until B
        // has replaced the service and a call is using the new generation.
        var remove = operation == "remove";
        var write = remove ? SingleRemoval(owner, "implicit", stamp, useTry, ct)
            : last.Replace(owner, "implicit", stamp, useTry, ct);
        journal.Receipt("before", initial);
        journal.Step("interrupt", new { writer = "B", condition = "stamp" });
        var preceding = await middle.Replace(owner, "stamp", stamp, false, ct).PublishAsync();
        journal.Receipt("writerB", preceding);
        manifest.CheckLatest(owner, preceding, 2, removed: false);
        await using var intermediate = await owner.AcquireGatewayAsync("api", manifest.Add, new("two", null), ct);
        Check(ReferenceEquals(intermediate.Instance, middle.Instance), "B's replacement was not selectable.");

        journal.Stamp("implicitEntry", owner.RevisionStamp);
        var next = await write.PublishAsync();
        journal.Receipt("writerA", next);
        manifest.CheckLatest(owner, next, 3, remove);
        manifest.CheckReceipt(owner, initial, 1);
        manifest.CheckReceipt(owner, preceding, 2);
        Check(!ReferenceEquals(preceding.Retirement, next.Retirement) &&
            preceding.Retirement is { RemainingCalls: 1, ReferencesReleased: false } &&
            next.Retirement is { RemainingCalls: 1, ReferencesReleased: false } &&
            first.Released == 0 && middle.Instance.Released == 0 &&
            await original.Instance.Add(40, ct) == 41 && await intermediate.Instance.Add(40, ct) == 42,
            "Successive writes did not retain the two displaced calls independently.");
        if (remove)
            await ExpectAsync<SharpLinkException>(async () =>
            {
                await using var unexpected = await owner.AcquireGatewayAsync("api", manifest.Add, new("three", null), ct);
            }, e => e.Code == SharpLinkErrorCode.RouteRetired);
        else await manifest.CheckRouteAsync(owner, last.Instance, ct);

        // Let the more recent retirement finish first. It must neither join
        // nor release the original call.
        await intermediate.DisposeAsync();
        await next.Retirement.WaitAsync(ct);
        journal.Receipt("releasedA", next);
        journal.Receipt("heldB", preceding);
        CheckSingleRelease(next);
        middle.CheckOwnership(true);
        Check(!preceding.Retirement.WhenReleased.IsCompleted && preceding.Retirement.RemainingCalls == 1 &&
            first.Released == 0, "A released the generation displaced by B.");
        await original.DisposeAsync();
        await preceding.Retirement.WaitAsync(ct);
        journal.Receipt("releasedB", preceding);
        CheckSingleRelease(preceding);
        await owner.DisposeAsync().AsTask().WaitAsync(ct);
        manifest.CheckLatest(owner, remove ? next : owner.LastChange, remove ? 3 : 4, removed: true);
        CheckSingleRelease(owner.LastChange);
        await node.DisposeAsync().AsTask().WaitAsync(ct);
        manifest.CheckReceipt(owner, preceding, 2);
        manifest.CheckReceipt(owner, next, 3);
        Check(first.Released == 1 && assets.Usage == default, "The first singleton or service graph leaked.");
        middle.CheckOwnership(true);
        last.CheckOwnership(!remove);
        journal.Receipt("withdrawn", owner.LastChange);
        journal.Step("ownership", new
        {
            first = first.Released,
            middle = middle.Instance.Released,
            last = last.Instance.Released,
            assets.References
        });
        if (operation == "instance") await last.Instance.DisposeAsync();
        journal.Step("after", new { node.State, last = last.Instance.Released, owner.Revision });
    }
}
