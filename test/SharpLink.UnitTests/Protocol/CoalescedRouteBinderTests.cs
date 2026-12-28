namespace SharpLink.UnitTests.Protocol;

public class CoalescedRouteBinderTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);

    [Test]
    public async Task LateBindShouldNotReplaceRepublishedRoutes()
    {
        const long contract = 500;
        var binder = new CoalescedRouteBinder();
        var replacement = RpcRouteId.Pack(2, 2);
        binder.PublishBoundRoutes(contract, [RpcRouteId.Pack(1, 1), default]);
        var old = new TaskCompletionSource<RpcRouteId[]>(TaskCreationOptions.RunContinuationsAsynchronously);

        // The missing second slot starts a bind for the old generation.
        var pending = binder.EnsureRouteAsync(contract, 1, token => new(old.Task.WaitAsync(Limit, token)));
        binder.Invalidate(contract);
        binder.PublishBoundRoutes(contract, [RpcRouteId.Pack(1, 2), replacement]);
        old.SetResult([RpcRouteId.Pack(1, 1), RpcRouteId.Pack(2, 1)]);
        var resolved = await pending.AsTask().WaitAsync(Limit);
        if (!binder.TryGetRoute(contract, 1, out var actual) || actual != replacement || resolved != replacement)
            throw new InvalidOperationException(
                $"Expected {replacement} after rebind, cached {actual}, resolved {resolved}.");
    }

    [Test]
    public async Task InvalidatingFirstBindShouldDetachItWithoutDroppingNextWaiters()
    {
        var binder = new CoalescedRouteBinder();
        var old = new TaskCompletionSource<RpcRouteId[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var next = new TaskCompletionSource<RpcRouteId[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = binder.EnsureRouteAsync(1, 0, token => new(old.Task.WaitAsync(Limit, token)));
        binder.Invalidate(1);
        var second = binder.EnsureRouteAsync(1, 0, token => new(next.Task.WaitAsync(Limit, token)));
        old.SetResult([RpcRouteId.Pack(1, 1)]);
        try
        {
            _ = await first.AsTask().WaitAsync(Limit);
            throw new InvalidOperationException("The retired generation was returned to a waiting caller.");
        }
        catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.Unavailable) { }

        var joined = binder.EnsureRouteAsync(1, 0, _ => throw new InvalidOperationException("Duplicate bind."));
        var replacement = RpcRouteId.Pack(1, 2);
        next.SetResult([replacement]);
        var results = await Task.WhenAll(second.AsTask(), joined.AsTask()).WaitAsync(Limit);
        if (results[0] != replacement || results[1] != replacement)
            throw new InvalidOperationException($"Expected {replacement}, got {results[0]} and {results[1]}.");
    }
}
