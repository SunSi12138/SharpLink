using System.Reflection;

namespace SharpLink.IntegrationTests;

public sealed class CallContextDemandTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task StaticUnaryHonorsDemandAcrossAwaitAndNestedCalls(bool intercepted)
    {
        var implementation = new CallContextDemandService();
        var builder = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .ReplaceService<ICallContextDemandService>(implementation);
        if (intercepted)
            builder.AddInterceptor(new ContextObserver());
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = builder.Build();
        await using var client = SharpClientBuilder.Create().UseTcp("127.0.0.1", port).UseRequestTimeout().Build();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await server.StartAsync(guard.Token);
        await client.ConnectAsync(guard.Token);
        var service = await client.PrepareTestServiceAsync<ICallContextDemandService>();
        implementation.Child = service;

        var ordinary = await service.PlainAsync(17);
        Require(ordinary == (intercepted ? 18 : 17), "only the interceptor needs an ambient context for Plain");
        var budget = await service.ParentAsync().AsTask().WaitAsync(guard.Token);
        Require(budget is > 0 and <= 5000,
            $"the child requested 60 seconds but must inherit its parent's 5-second cap; got {budget} ms");
        Require(implementation.ParentSnapshot is { } parent && implementation.ChildSnapshot is { } child &&
                !ReferenceEquals(parent, child) && !string.IsNullOrEmpty(parent.SessionId),
            "nested calls must have separate snapshots that remain readable after return");
        Require(SharpLinkCallContext.Current is null, "no server context flows back to the caller");

        var calls = implementation.ChildCalls;
        try
        {
            await service.ChildAsync(new SharpLinkCallContextSnapshot("caller", null));
            throw new InvalidOperationException("the proxy accepted a client-supplied server context");
        }
        catch (ArgumentException error) when (error.ParamName == "context") { }
        Require(implementation.ChildCalls == calls, "a client-supplied snapshot never reaches dispatch");
    }

    private static void Require(bool condition, string detail)
    {
        if (!condition) throw new InvalidOperationException(detail);
    }

    private sealed class ContextObserver : ISharpLinkServerInterceptor
    {
        public async ValueTask InvokeAsync(SharpLinkServerInvocationContext context, SharpLinkServerInvocationDelegate next)
        {
            Require(ReferenceEquals(SharpLinkCallContext.Current, context), "middleware owns the current snapshot");
            await next(context);
            Require(ReferenceEquals(SharpLinkCallContext.Current, context), "middleware scope restored after next");
        }
    }
}

[RpcContract]
public interface ICallContextDemandService : IService
{
    [NonCancellable]
    ValueTask<int> PlainAsync(int value);
    [NonCancellable, Sdk.Timeout(5)]
    ValueTask<int> ParentAsync(SharpLinkCallContextSnapshot? context = null);
    [NonCancellable, Sdk.Timeout(60)]
    ValueTask<int> ChildAsync(SharpLinkCallContextSnapshot? context = null);
}

[RpcService]
public sealed class CallContextDemandService : ICallContextDemandService
{
    internal ICallContextDemandService Child = null!;
    internal SharpLinkCallContextSnapshot? ParentSnapshot, ChildSnapshot;
    internal int ChildCalls;

    public ValueTask<int> PlainAsync(int value)
        => ValueTask.FromResult(SharpLinkCallContext.Current is null ? value : value + 1);

    public async ValueTask<int> ParentAsync(SharpLinkCallContextSnapshot? context = null)
    {
        ParentSnapshot = context;
        await Task.Yield();
        if (context is null || !ReferenceEquals(context, SharpLinkCallContext.Current))
            throw new InvalidOperationException("parent context missing after suspension");
        var remaining = await Child.ChildAsync();
        if (!ReferenceEquals(context, SharpLinkCallContext.Current))
            throw new InvalidOperationException("nested call did not restore the parent's scope");
        return remaining;
    }

    public ValueTask<int> ChildAsync(SharpLinkCallContextSnapshot? context = null)
    {
        ChildCalls++;
        ChildSnapshot = context;
        if (context is null || !ReferenceEquals(context, SharpLinkCallContext.Current))
            throw new InvalidOperationException("wrong child snapshot");
        // The receiver's monotonic deadline is intentionally not a public wall-clock API.
        var deadline = typeof(SharpLinkCallContextSnapshot)
            .GetProperty("LocalRpcDeadline", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(context)!;
        var remaining = (TimeSpan)deadline.GetType().GetMethod("GetRemaining",
            BindingFlags.NonPublic | BindingFlags.Instance, [typeof(TimeProvider)])!.Invoke(deadline, [TimeProvider.System])!;
        return ValueTask.FromResult(checked((int)remaining.TotalMilliseconds));
    }
}
