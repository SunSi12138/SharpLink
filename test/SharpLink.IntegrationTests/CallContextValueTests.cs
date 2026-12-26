using System.Reflection;
using System.Threading.Channels;

namespace SharpLink.IntegrationTests;

public sealed class CallContextValueTests
{
    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task ExplicitValueSurvivesSuspensionAndCapsPreparedChild(bool middleware, bool queued)
    {
        var service = new ValueFactsService();
        var builder = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .UseAuthenticator(SharpLinkAuthenticator.CreateServer(static (_, _) => ValueTask.FromResult(
                SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("local-test")))))
            .RequireAuthentication().ReplaceService<IValueFactsService>(service);
        await using var workers = queued ? new WorkerQueueInterceptor() : null;
        if (workers is not null) builder.AddInterceptor(workers);
        if (middleware) builder.AddInterceptor(new InvocationObserver());

        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var server = builder.Build();
        await using var client = SharpClientBuilder.Create().UseTcp("127.0.0.1", port).UseRequestTimeout()
            .UseAuthenticator(SharpLinkAuthenticator.CreateClient(static _ =>
                ValueTask.FromResult<ReadOnlyMemory<byte>>(new byte[] { 1 }))).Build();
        await server.StartAsync(guard.Token);
        await client.ConnectAsync(guard.Token);
        var labels = new SharpLinkMetadata(
            new KeyValuePair<string, string>("label", "parent"),
            new KeyValuePair<string, string>("label", "retained"));
        var parent = client.CreateProxy<IValueFactsService>(new RpcProxyOptions { Metadata = labels });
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
            if (await Task.WhenAny(service.Entered.Task, pending).WaitAsync(guard.Token) == pending)
                await pending; // Surface a pipeline failure instead of timing out at the entry barrier.
            if (pending.IsCompleted) throw new InvalidOperationException("expected genuinely suspended parent");
            if (await other.Service.ReadAsync() != "other") throw new InvalidOperationException("wrong second request metadata");
        }
        finally { service.Release.TrySetResult(); }
        var remaining = await pending.WaitAsync(guard.Token);
        if (remaining is <= 0 or > 5000 || service.Saved.Metadata is not { } saved || !saved.SequenceEqual(labels))
            throw new InvalidOperationException($"wrong inherited budget ({remaining} ms) or retained metadata");
        try
        {
            await other.Service.ReadAsync(service.Saved);
            throw new InvalidOperationException("the proxy accepted a non-default injected value");
        }
        catch (ArgumentException e) when (e.ParamName == "context") { }

        // The interceptor's worker queue above is not the production Admission queue.
        if (!middleware && !queued)
            await ExplicitValueSurvivesProductionAdmissionWaitAsync();
    }

    private static async Task ExplicitValueSurvivesProductionAdmissionWaitAsync()
    {
        var service = new ValueFactsService { InvokeChild = static _ => ValueTask.FromResult(42) };
        var builder = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .UseAuthenticator(SharpLinkAuthenticator.CreateServer(static (_, _) => ValueTask.FromResult(
                SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("local-test")))))
            .RequireAuthentication().ReplaceService<IValueFactsService>(service)
            .UseAdmissionControl(options =>
            {
                options.Global.UseConcurrency(1);
                options.MaxQueuedCalls = 1;
                options.MaxQueuedBytes = 64 * 1024;
                options.MaxQueueDelay = TimeSpan.FromSeconds(10);
            });
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var server = builder.Build();
        await using var client = SharpClientBuilder.Create().UseTcp("127.0.0.1", port).UseRequestTimeout()
            .UseAuthenticator(SharpLinkAuthenticator.CreateClient(static _ =>
                ValueTask.FromResult<ReadOnlyMemory<byte>>(new byte[] { 1 }))).Build();
        await server.StartAsync(guard.Token);
        await client.ConnectAsync(guard.Token);
        var holder = client.CreateProxy<IValueFactsService>(new RpcProxyOptions { Metadata = Label("holder") });
        var waiter = client.CreateProxy<IValueFactsService>(new RpcProxyOptions { Metadata = Label("waiter") });
        await holder.PrepareAsync(TimeSpan.FromSeconds(5), guard.Token);
        await waiter.PrepareAsync(TimeSpan.FromSeconds(5), guard.Token);

        var kernel = ((SharpLinkServer)server).OwnedAdmissionProgramForTests?.Kernel ??
            throw new InvalidOperationException("production Admission was not enabled");
        var active = holder.Service.ParentAsync().AsTask();
        Task<string> deferred;
        try
        {
            if (await Task.WhenAny(service.Entered.Task, active).WaitAsync(guard.Token) == active)
                await active;
            if (active.IsCompleted)
                throw new InvalidOperationException("the first handler did not hold the admission permit");

            deferred = waiter.Service.ReadAsync().AsTask();
            while (kernel.QueuedCalls == 0 && !active.IsCompleted && !deferred.IsCompleted)
                await Task.Delay(5, guard.Token);
            if (active.IsCompleted)
                _ = await active;
            if (deferred.IsCompleted)
                _ = await deferred; // Surface the original fault, if any.
            if (kernel.QueuedCalls != 1 || kernel.ActivePermits != 1 ||
                active.IsCompleted || deferred.IsCompleted || Volatile.Read(ref service.ReadCalls) != 0)
                throw new InvalidOperationException("the second RPC did not wait in production Admission before dispatch");
        }
        finally { service.Release.TrySetResult(); }

        if (await active.WaitAsync(guard.Token) != 42 || await deferred.WaitAsync(guard.Token) != "waiter" ||
            service.Saved.Metadata?[0].Value != "holder" || service.LastRead.SessionId != service.Saved.SessionId ||
            kernel.QueuedCalls != 0 ||
            Volatile.Read(ref service.ReadCalls) != 1)
            throw new InvalidOperationException("queued explicit value crossed request/session boundaries or did not drain");
    }

    private static SharpLinkMetadata Label(string label) => new(new KeyValuePair<string, string>("label", label));

    private sealed class WorkerQueueInterceptor : ISharpLinkServerInterceptor, IAsyncDisposable
    {
        private sealed record Work(SharpLinkServerInvocationContext Context,
            SharpLinkServerInvocationDelegate Next, TaskCompletionSource Done);

        private readonly Channel<Work> _queue = Channel.CreateUnbounded<Work>();
        private readonly Task _workers;

        // Two independently running workers: the parent can stay suspended while another call completes.
        internal WorkerQueueInterceptor() => _workers = Task.WhenAll(ConsumeAsync(), ConsumeAsync());

        public ValueTask InvokeAsync(SharpLinkServerInvocationContext context, SharpLinkServerInvocationDelegate next)
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!_queue.Writer.TryWrite(new(context, next, done)))
                throw new InvalidOperationException("test worker queue closed");
            return new ValueTask(done.Task);
        }

        private async Task ConsumeAsync()
        {
            await foreach (var work in _queue.Reader.ReadAllAsync())
            {
                try
                {
                    var call = work.Context.Call;
                    if (call.SessionId is null) throw new InvalidOperationException("missing worker call");
                    await work.Next(work.Context);
                    if (work.Context.Call.SessionId != call.SessionId || work.Context.Call.Metadata != call.Metadata)
                        throw new InvalidOperationException("worker call changed while invoking next");
                    work.Done.SetResult();
                }
                catch (Exception error)
                {
                    work.Done.SetException(error);
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            _queue.Writer.Complete();
            await _workers;
        }
    }

    private sealed class InvocationObserver : ISharpLinkServerInterceptor
    {
        public ValueTask InvokeAsync(SharpLinkServerInvocationContext invocation, SharpLinkServerInvocationDelegate next)
            => invocation.Call.Authentication?.Subject == "local-test" ? next(invocation) :
                throw new InvalidOperationException("interceptor lost its explicit invocation");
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
    internal Func<SharpLinkCallContextValue, ValueTask<int>> InvokeChild = null!;
    internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal SharpLinkCallContextValue Saved, LastRead;
    internal int ReadCalls;

    private void Check(in SharpLinkCallContextValue context)
    {
        if (context.SessionId is null || context.Authentication?.Subject != "local-test")
            throw new InvalidOperationException("wrong explicit call facts");
    }

    public ValueTask<string> ReadAsync(SharpLinkCallContextValue context = default)
    {
        Check(in context);
        LastRead = context;
        Interlocked.Increment(ref ReadCalls);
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
