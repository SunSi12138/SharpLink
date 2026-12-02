using System.Reflection;

namespace SharpLink.IntegrationTests;

public sealed class CallContextValueTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ExplicitValueSurvivesSuspensionAndCapsPreparedChild(bool middleware)
    {
        var service = new ValueFactsService { ExpectAmbient = middleware };
        var builder = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .UseAuthenticator(SharpLinkAuthenticator.CreateServer(static (_, _) => ValueTask.FromResult(
                SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("local-test")))))
            .RequireAuthentication().ReplaceService<IValueFactsService>(service);
        if (middleware) builder.AddInterceptor(new AmbientObserver());

        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var server = builder.Build();
        await using var client = SharpClientBuilder.Create().UseTcp("127.0.0.1", port).UseRequestTimeout()
            .UseAuthenticator(SharpLinkAuthenticator.CreateClient(static _ =>
                ValueTask.FromResult<ReadOnlyMemory<byte>>(new byte[] { 1 }))).Build();
        await server.StartAsync(guard.Token);
        await client.ConnectAsync(guard.Token);
        var parent = client.CreateProxy<IValueFactsService>(new RpcProxyOptions { Metadata = Label("parent") });
        var other = client.CreateProxy<IValueFactsService>(new RpcProxyOptions { Metadata = Label("other") });
        var channel = client.CreateContractChannel(client.GetLocalContract<IValueFactsService>());
        await parent.PrepareAsync(TimeSpan.FromSeconds(5), guard.Token);
        await other.PrepareAsync(TimeSpan.FromSeconds(5), guard.Token);
        await channel.PrepareAsync(TimeSpan.FromSeconds(5), guard.Token);

        var loaded = SharpLinkAssemblyManifestLoader.TryLoad(typeof(IValueFactsService).Assembly, out var manifest);
        if (!loaded.Succeeded) throw new InvalidOperationException("missing generated test manifest");
        var child = manifest!.Contracts.Single(x => x.ContractType == typeof(IValueFactsService)).Methods
            .Single(x => x.Name == nameof(IValueFactsService.ChildAsync)).Invocation;
        var response = channel.RuntimeContext.Codecs.GetCodec<int>();
        service.InvokeChild = context => channel.InvokeChildUnaryAsync(child, default(RpcEmptyRequest),
            RpcEmptyRequestCodec.Instance, response, in context, cancellationToken: guard.Token);

        var pending = parent.Service.ParentAsync().AsTask();
        try
        {
            await service.Entered.Task.WaitAsync(guard.Token);
            if (pending.IsCompleted) throw new InvalidOperationException("expected genuinely suspended parent");
            if (await other.Service.ReadAsync() != "other") throw new InvalidOperationException("wrong second request metadata");
        }
        finally { service.Release.TrySetResult(); }
        var remaining = await pending.WaitAsync(guard.Token);
        if (remaining is <= 0 or > 5000 || service.Saved.Metadata?[0].Value != "parent")
            throw new InvalidOperationException($"wrong inherited budget ({remaining} ms) or retained metadata");
        try
        {
            await other.Service.ReadAsync(service.Saved);
            throw new InvalidOperationException("the proxy accepted a non-default injected value");
        }
        catch (ArgumentException e) when (e.ParamName == "context") { }
    }

    private static SharpLinkMetadata Label(string label) => new(new KeyValuePair<string, string>("label", label));

    private sealed class AmbientObserver : ISharpLinkServerInterceptor
    {
        public ValueTask InvokeAsync(SharpLinkServerInvocationContext invocation, SharpLinkServerInvocationDelegate next)
            => ReferenceEquals(SharpLinkCallContext.Current, invocation) ? next(invocation) :
                throw new InvalidOperationException("interceptor lost its ambient invocation");
    }
}

[RpcContract]
public interface IValueFactsService : IService
{
    [NonCancellable]
    ValueTask<string> ReadAsync(SharpLinkCallContextValue context = default);
    [NonCancellable, Sdk.Timeout(5)]
    ValueTask<int> ParentAsync(SharpLinkCallContextValue context = default);
    [NonCancellable, Sdk.Timeout(60)]
    ValueTask<int> ChildAsync(SharpLinkCallContextValue context = default);
}

[RpcService]
public sealed class ValueFactsService : IValueFactsService
{
    internal bool ExpectAmbient;
    internal Func<SharpLinkCallContextValue, ValueTask<int>> InvokeChild = null!;
    internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal SharpLinkCallContextValue Saved;

    private void Check(in SharpLinkCallContextValue context)
    {
        if (context.SessionId is null || context.Authentication?.Subject != "local-test" ||
            (SharpLinkCallContext.Current is not null) != ExpectAmbient)
            throw new InvalidOperationException("wrong call facts or ambient mode");
    }

    public ValueTask<string> ReadAsync(SharpLinkCallContextValue context = default)
    {
        Check(in context);
        return ValueTask.FromResult(context.Metadata?[0].Value ?? "missing");
    }

    public async ValueTask<int> ParentAsync(SharpLinkCallContextValue context = default)
    {
        Check(in context);
        Entered.TrySetResult();
        await Release.Task;
        Check(in context);
        Saved = context;
        return await InvokeChild(context);
    }

    public ValueTask<int> ChildAsync(SharpLinkCallContextValue context = default)
    {
        Check(in context);
        if (context.Metadata is not null)
            throw new InvalidOperationException("explicit parent cap must not forward parent metadata");
        // Observe the receiver's internal clock without exposing a new absolute deadline API.
        var deadline = typeof(SharpLinkCallContextValue)
            .GetProperty("Deadline", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(context)!;
        var remaining = (TimeSpan)deadline.GetType().GetMethod("GetRemaining",
            BindingFlags.NonPublic | BindingFlags.Instance, [typeof(TimeProvider)])!.Invoke(deadline, [TimeProvider.System])!;
        return ValueTask.FromResult(checked((int)remaining.TotalMilliseconds));
    }
}
