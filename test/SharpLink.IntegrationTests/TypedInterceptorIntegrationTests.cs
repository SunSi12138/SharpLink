using System.Runtime.Loader;
using System.Threading.Tasks.Sources;

namespace SharpLink.IntegrationTests;

public sealed class TypedInterceptorIntegrationTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RewritesAndShortCircuitsGeneratedShapes(bool sharedMemory)
    {
        var service = new TypedInterceptionService();
        await using var harness = await Harness.StartAsync(service, sharedMemory);
        var server = harness.Server;
        var client = harness.Client;

        Configure(server, ITypedInterceptionServiceSharpLinkMethods.TransformAsync,
            static (call, next) =>
            {
                Check(call.Facts.Context.Authentication?.Subject == "typed-test", "lost server identity");
                Check(!call.TryGetClientOptions(out _), "a Server stage was granted outgoing Client metadata access");
                Check(call.Facts.Context.Metadata?[0].Value == "open", "lost request metadata");
                Check(call.Facts.Context.GetRemainingDeadline() is { } remaining && remaining > TimeSpan.Zero,
                    "lost the receiver deadline");
                Check(SharpLinkCallContext.Current is null, "explicit typed call installed ambient context");
                Check(call.Request.value == call.Request.value, "request read changed");
                return next.InvokeAsync(new(call.Request.value + 1, call.Request.text));
            },
            static async (call, next) =>
                call.Request.value == 8 ? 80 : 2 * await next.InvokeAsync().ConfigureAwait(false));

        Check(await client.TransformAsync(2, "abc") == 12, "typed request/result rewrite did not reach the wire");
        Check(await client.TransformAsync(7, null) == 80 && service.TransformEntries == 1, "typed short circuit invoked the service");
        Check(await client.TransformAsync(3, null) == 8, "nullable payload did not round trip");

        Configure(server, ITypedInterceptionServiceSharpLinkMethods.AckAsync,
            static (_, _) => ValueTask.FromResult(default(SharpLinkTypedNoResult)));
        await client.AckAsync();
        Check(service.Acks == 0, "ACK short circuit invoked the service");

        var notify = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Configure(server, ITypedInterceptionServiceSharpLinkMethods.NotifyAsync,
            (_, _) =>
            {
                notify.TrySetResult();
                return ValueTask.FromResult(default(SharpLinkTypedNoResult));
            });
        await client.NotifyAsync(5);
        await notify.Task.WaitAsync(harness.Stop);
        Check(service.Notifications == 0, "OneWay short circuit invoked the service");

        Configure(server, ITypedInterceptionServiceSharpLinkMethods.NotifyUploadAsync,
            static (_, next) => next.InvokeAsync());
        await client.NotifyUploadAsync(Sequence(8, 5), harness.Stop);
        Check(await service.OneWayInputSeen.Task.WaitAsync(harness.Stop) == 13,
            "OneWay input items were not delivered through the typed terminal");

        Configure(server, ITypedInterceptionServiceSharpLinkMethods.UploadAsync,
            static async (call, next) => call.Request.skip ? 41 : 2 * await next.InvokeAsync().ConfigureAwait(false));
        Check(await client.UploadAsync(false, Sequence(1, 2), harness.Stop) == 6, "inbound stream was not joined");
        Check(await client.UploadAsync(true, Sequence(3, 4), harness.Stop) == 41 && service.Uploads == 1,
            "upload short circuit did not drain its original input");

        Configure(server, ITypedInterceptionServiceSharpLinkMethods.DownloadAsync,
            static async (call, next) =>
            {
                if (call.Request.count == 8)
                {
                    await Task.Yield();
                    return Sequence(call.Request.count, 9);
                }
                return await next.InvokeAsync().ConfigureAwait(false);
            });
        Check((await CollectAsync(client.DownloadAsync(8, harness.Stop), harness.Stop)).SequenceEqual([8, 9]),
            "pending server stream replacement did not reach the protocol pump");
        Check((await CollectAsync(client.DownloadAsync(7, harness.Stop), harness.Stop)).SequenceEqual([7]),
            "explicit server context was lost inside the real iterator");

        Configure(server, ITypedInterceptionServiceSharpLinkMethods.ExchangeAsync,
            static (_, next) => next.InvokeAsync());
        Check((await CollectAsync(client.ExchangeAsync(Sequence(5, 6), harness.Stop), harness.Stop)).SequenceEqual([5, 6]),
            "duplex typed next did not retain its original inbound stream");

        Check(await client.TransformAsync(1, "") == 4, "connection did not recover after stream completion");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RemovingTypedStagesPreservesExplicitContext(bool stream)
    {
        var service = new TypedInterceptionService { RequireExplicitTransform = true };
        await using var harness = await Harness.StartAsync(service, sharedMemory: false);
        var legacy = new ObserveLegacyAmbient();
        harness.Server.ReplaceInterceptors([legacy]);

        if (stream)
            await CheckWithAndWithoutStages(ITypedInterceptionServiceSharpLinkMethods.DownloadAsync, async () =>
                Check((await CollectAsync(harness.Client.DownloadAsync(7, harness.Stop), harness.Stop)).SequenceEqual([7]),
                    "explicit iterator did not complete"));
        else
            await CheckWithAndWithoutStages(ITypedInterceptionServiceSharpLinkMethods.TransformAsync, async () =>
                Check(await harness.Client.TransformAsync(2, "abc") == 5, "explicit handler did not complete"));

        await legacy.BothCompleted.Task.WaitAsync(harness.Stop);
        harness.Server.ReplaceInterceptors([new DenyLegacy()]);
        var entries = service.TransformEntries;
        Check(await CaptureFailureAsync(harness.Client.TransformAsync(2, null)) == SharpLinkErrorCode.AuthorizationDenied &&
              service.TransformEntries == entries, "explicit direct dispatch bypassed legacy authorization");

        async Task CheckWithAndWithoutStages<TRequest, TResult>(SharpLinkTypedMethod<TRequest, TResult> method,
            Func<Task> check)
        {
            Configure(harness.Server, method, static (_, next) => next.InvokeAsync());
            await check();
            Check(harness.Server.TryReplaceTypedInterceptors(method, []).Succeeded, "could not remove typed stages");
            await check();
        }
    }

    [Test]
    public async Task ConfiguredTypedPolicyCannotBeSkippedByAnUnmarkedStub()
    {
        var service = new TypedInterceptionService();
        await using var harness = await Harness.StartAsync(service, sharedMemory: false);
        var loaded = SharpLinkAssemblyManifestLoader.TryLoad(typeof(ITypedInterceptionService).Assembly, out var manifest);
        Check(loaded.Succeeded, "typed contract fixture manifest was not available");
        var unmarked = manifest!.Contracts.Single(x => x.ContractType == typeof(ITypedInterceptionService)).Methods
            .Single(x => x.Name == nameof(ITypedInterceptionService.DirectAsync)).Invocation;
        // Models a host configured with a newer generated binding than the active service stub.
        var token = new SharpLinkTypedMethod<RpcEmptyRequest, int>(unmarked, SharpLinkTypedContextMode.Ambient);
        Configure(harness.Server, token, static (_, _) => ValueTask.FromResult(97));
        harness.Server.ReplaceInterceptors([new DenyLegacy()]);
        Check(await CaptureFailureAsync(harness.Client.DirectAsync()) == SharpLinkErrorCode.AuthorizationDenied &&
              service.DirectEntries == 0, "an invalid typed binding bypassed legacy authorization");
        harness.Server.ReplaceInterceptors([]);
        Check(await CaptureFailureAsync(harness.Client.DirectAsync()) == SharpLinkErrorCode.FailedPrecondition &&
              service.DirectEntries == 0, "an unmarked stub bypassed a configured typed policy");

        Check(harness.Server.TryReplaceTypedInterceptors(token, []).Succeeded, "typed policy was not removed");
        Check(await harness.Client.DirectAsync() == 17 && service.DirectEntries == 1,
            "removing typed policy changed the ordinary generated dispatch");
    }

    [Test]
    public async Task PendingNextKeepsItsGenerationAndLegacyAuthorization()
    {
        var service = new TypedInterceptionService();
        await using var harness = await Harness.StartAsync(service, sharedMemory: false);
        SharpLinkTypedCallFacts retained = default;
        // Capture the authority only to verify that it stops being usable on stage exit.
        Action? useExpiredHandle = null;
        var oldEntries = 0;
        var newEntries = 0;
        Configure(harness.Server, ITypedInterceptionServiceSharpLinkMethods.PendingAsync,
            async (call, next) =>
            {
                Interlocked.Increment(ref oldEntries);
                retained = call.Facts;
                useExpiredHandle = () => _ = next.InvokeAsync();
                var result = await next.InvokeAsync().ConfigureAwait(false);
                Check(call.Facts.Context.Metadata?[0].Value == "open", "old suspended call lost its original facts");
                Check(SharpLinkCallContext.Current?.SessionId == retained.Context.SessionId,
                    "ambient context was not restored after actual suspension");
                return result + 1;
            });

        var oldCall = AwaitAsync(harness.Client.PendingAsync(1));
        try
        {
            await RequirePendingAsync(service.Pending.Registered.Task, oldCall, harness.Stop);
            Configure(harness.Server, ITypedInterceptionServiceSharpLinkMethods.PendingAsync,
                (call, _) =>
                {
                    Interlocked.Increment(ref newEntries);
                    Check(call.Request.id == 2 && call.Facts.Context.SessionId == retained.Context.SessionId,
                        "the new generation changed the request or physical session");
                    return ValueTask.FromResult(22);
                });
            Check(await harness.Client.PendingAsync(2) == 22 && !oldCall.IsCompleted,
                "typed replacement did not isolate the two concurrent generations");
        }
        finally { service.Pending.Publish(); }
        Check(await oldCall.WaitAsync(harness.Stop) == 11 && service.Pending.Consumed == 1,
            "old pending handler was not consumed exactly once");
        Check(retained.Context.Metadata?[0].Value == "open" && oldEntries == 1 && newEntries == 1,
            "shared facts and generations were not independent");
        RejectExpired(useExpiredHandle!);

        harness.Server.ReplaceInterceptors([new DenyLegacy()]);
        var failure = await CaptureFailureAsync(harness.Client.PendingAsync(2));
        Check(failure == SharpLinkErrorCode.AuthorizationDenied && newEntries == 1,
            "typed policy skipped the configured legacy authorization");
    }

    [Test]
    [NotInParallel]
    public async Task RetiredTypedInterceptorAssemblyUnloadsAfterItsPendingCall()
    {
        var service = new TypedInterceptionService();
        await using var harness = await Harness.StartAsync(service, sharedMemory: false);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        AssemblyLoadContext? load = InstallCollectibleStage(harness.Server, entered, resume.Task);
        var oldCall = harness.Client.PluginAsync();
        try
        {
            await RequirePendingAsync(entered.Task, oldCall, harness.Stop);
            Configure(harness.Server, ITypedInterceptionServiceSharpLinkMethods.PluginAsync,
                static (_, _) => ValueTask.FromResult(90));
            var unloaded = StartUnload(ref load);
            Check(await harness.Client.PluginAsync() == 90 && !oldCall.IsCompleted && unloaded.IsAlive,
                "a published replacement must leave the physically pending old interceptor alive");
            resume.SetResult();
            Check(await oldCall.WaitAsync(harness.Stop) == 9 && service.PluginEntries == 1,
                "the pending callable did not run its original next exactly once");

            for (var retry = 0; retry < 25 && unloaded.IsAlive; retry++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                if (unloaded.IsAlive)
                    await Task.Delay(25, harness.Stop);
            }
            Check(!unloaded.IsAlive, "the retired typed interceptor assembly is still rooted after physical drain");
            GC.KeepAlive(harness.Server);
        }
        finally
        {
            resume.TrySetResult();
            load?.Unload();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static AssemblyLoadContext InstallCollectibleStage(ISharpLinkServer server, TaskCompletionSource entered, Task resume)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Sharplink.slnx")))
            root = root.Parent;
        if (root is null)
            throw new DirectoryNotFoundException("Could not find the DynamicServices test build.");
        var fixture = Path.Combine(root.FullName, "test", "SharpLink.DynamicServices", "bin", "Release", "net10.0",
            "SharpLink.DynamicPlugin.Services.dll");

        var load = new AssemblyLoadContext("typed-interceptor-fixture", isCollectible: true);
        try
        {
            _ = load.LoadFromAssemblyPath(Path.Combine(Path.GetDirectoryName(fixture)!, "SharpLink.DynamicPlugin.Contracts.dll"));
            var type = load.LoadFromAssemblyPath(fixture).GetType("SharpLink.DynamicPlugin.TypedInterceptorFixture", throwOnError: true)!;
            var stage = (ISharpLinkTypedInterceptor<RpcEmptyRequest, int>)Activator.CreateInstance(type, entered, resume)!;
            Check(server.TryReplaceTypedInterceptors(ITypedInterceptionServiceSharpLinkMethods.PluginAsync, [stage]).Succeeded,
                "could not register collectible typed stages");
            return load;
        }
        catch
        {
            load.Unload();
            throw;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference StartUnload(ref AssemblyLoadContext? load)
    {
        var context = load ?? throw new InvalidOperationException("Missing test interceptor context.");
        load = null;
        var result = new WeakReference(context);
        context.Unload();
        return result;
    }

    [Test]
    public async Task AbandonedNextRetainsCallServiceUntilHandlerAndDisposeDrain()
    {
        var service = new TypedInterceptionService { HoldDisposal = true };
        await using var harness = await Harness.StartAsync(service, sharedMemory: false, callLifetime: true);
        Configure(harness.Server, ITypedInterceptionServiceSharpLinkMethods.PendingAsync,
            static (call, next) =>
            {
                _ = next.InvokeAsync();
                return ValueTask.FromResult(-1);
            });

        var call = AwaitAsync(harness.Client.PendingAsync(1));
        try
        {
            await RequirePendingAsync(service.Pending.Registered.Task, call, harness.Stop);
            Check(!service.DisposeEntered.Task.IsCompleted, "dropping next began scope disposal early");
            service.Pending.Publish();
            await service.DisposeEntered.Task.WaitAsync(harness.Stop);
            Check(service.Pending.Consumed == 1 && !call.IsCompleted, "wire failure did not wait for physical disposal");
        }
        finally
        {
            service.Pending.Publish();
            service.DisposeRelease.TrySetResult();
        }

        Check(await CaptureFailureAsync(new ValueTask<int>(call.WaitAsync(harness.Stop))) == SharpLinkErrorCode.Internal &&
              service.DisposeCount == 1, "call scope was not disposed exactly once");
    }

    [Test]
    public async Task PendingRootThatDiscardsNextStillJoinsTheHandler()
    {
        var service = new TypedInterceptionService();
        await using var harness = await Harness.StartAsync(service, sharedMemory: false);
        var finishStage = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<SharpLinkTypedCallFacts>? readRoot = null;
        Configure(harness.Server, ITypedInterceptionServiceSharpLinkMethods.PendingAsync,
            async (call, next) =>
            {
                readRoot = () => call.Facts;
                _ = next.InvokeAsync();
                await finishStage.Task.ConfigureAwait(false);
                finishing.TrySetResult();
                return -1;
            });
        var rpc = AwaitAsync(harness.Client.PendingAsync(1));
        try
        {
            await RequirePendingAsync(service.Pending.Registered.Task, rpc, harness.Stop);
            finishStage.TrySetResult();
            await finishing.Task.WaitAsync(harness.Stop);
            // Confirm the root stage closed, not just that its user callback was returning.
            while (IsStageLive(readRoot!))
                await Task.Delay(1, harness.Stop);
            Check(!rpc.IsCompleted && service.Pending.Consumed == 0,
                "the pending root replied before its discarded handler physically completed");
        }
        finally
        {
            finishStage.TrySetResult();
            service.Pending.Publish();
        }
        Check(await CaptureFailureAsync(new ValueTask<int>(rpc.WaitAsync(harness.Stop))) == SharpLinkErrorCode.Internal &&
            service.Pending.Consumed == 1, "pending root lost failure order or physical ownership");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DroppedOrFaultedNextDrainsTheOriginalSource(bool drop)
    {
        var service = new TypedInterceptionService();
        await using var harness = await Harness.StartAsync(service, sharedMemory: false);
        Configure(harness.Server, ITypedInterceptionServiceSharpLinkMethods.PendingAsync,
            (_, next) =>
            {
                var launched = next.InvokeAsync();
                return drop ? ValueTask.FromResult(-1) : launched;
            });
        var call = AwaitAsync(harness.Client.PendingAsync(1));
        try { await RequirePendingAsync(service.Pending.Registered.Task, call, harness.Stop); }
        finally
        {
            service.Pending.Publish(drop ? null : new SharpLinkException(SharpLinkErrorCode.InvalidArgument, "typed fault"));
        }

        var code = await CaptureFailureAsync(new ValueTask<int>(call.WaitAsync(harness.Stop)));
        Check(code == (drop ? SharpLinkErrorCode.Internal : SharpLinkErrorCode.InvalidArgument) &&
              service.Pending.Consumed == 1, "typed abandonment/fault changed consumption or error mapping");
        Check(await harness.Client.TransformAsync(2, null) == 2, "connection did not recover after the terminal");
    }

    private static void Configure<TRequest, TResult>(ISharpLinkServer server, SharpLinkTypedMethod<TRequest, TResult> method,
        params Func<SharpLinkTypedInvocation<TRequest, TResult>, SharpLinkTypedNext<TRequest, TResult>, ValueTask<TResult>>[] stages)
        => Check(server.TryReplaceTypedInterceptors(method,
            stages.Select(static stage => new Stage<TRequest, TResult>(stage))).Succeeded,
            "could not replace typed stages");

    private sealed class Stage<TRequest, TResult>(
        Func<SharpLinkTypedInvocation<TRequest, TResult>, SharpLinkTypedNext<TRequest, TResult>, ValueTask<TResult>> action)
        : ISharpLinkTypedInterceptor<TRequest, TResult>
    {
        public ValueTask<TResult> InvokeAsync(SharpLinkTypedInvocation<TRequest, TResult> invocation,
            SharpLinkTypedNext<TRequest, TResult> next) => action(invocation, next);
    }

    private sealed class DenyLegacy : ISharpLinkServerInterceptor
    {
        public ValueTask InvokeAsync(SharpLinkServerInvocationContext context, SharpLinkServerInvocationDelegate next)
            => throw new SharpLinkException(SharpLinkErrorCode.AuthorizationDenied, "legacy authorization denied");
    }

    private sealed class ObserveLegacyAmbient : ISharpLinkServerInterceptor
    {
        private SharpLinkServerInvocationContext? _firstContext;
        private int _completed;
        internal TaskCompletionSource BothCompleted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask InvokeAsync(SharpLinkServerInvocationContext context, SharpLinkServerInvocationDelegate next)
        {
            Check(ReferenceEquals(SharpLinkCallContext.Current, context) && context.Authentication?.Subject == "typed-test",
                "legacy middleware lost its ambient identity before next");
            if (Interlocked.CompareExchange(ref _firstContext, context, null) is { } first)
                Check(first.SessionId == context.SessionId, "removing the typed stages changed the physical session");

            await next(context).ConfigureAwait(false);
            Check(ReferenceEquals(SharpLinkCallContext.Current, context), "explicit next did not restore legacy ambient");
            if (Interlocked.Increment(ref _completed) == 2)
                BothCompleted.TrySetResult();
        }
    }

    private static async Task RequirePendingAsync(Task registered, Task call, CancellationToken stop)
    {
        if (await Task.WhenAny(registered, call).WaitAsync(stop) == call)
            await call;
        Check(!call.IsCompleted, "the call was not genuinely pending after registration");
    }

    private static async Task<int> AwaitAsync(ValueTask<int> call) => await call;

    private static async Task<SharpLinkErrorCode> CaptureFailureAsync(ValueTask<int> call)
    {
        try { _ = await call; }
        catch (SharpLinkException e) { return e.Code; }
        throw new InvalidOperationException("Expected the RPC to fail.");
    }

    private static bool IsStageLive(Func<SharpLinkTypedCallFacts> read)
    {
        try { _ = read(); return true; }
        catch (InvalidOperationException) { return false; }
    }

    private static void RejectExpired(Action action)
    {
        try { action(); }
        catch (InvalidOperationException) { return; }
        throw new InvalidOperationException("An expired typed continuation started another call.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static async IAsyncEnumerable<int> Sequence(int first, int second)
    {
        yield return first;
        await Task.Yield();
        yield return second;
    }

    private static async Task<List<int>> CollectAsync(IAsyncEnumerable<int> stream, CancellationToken stop)
    {
        var values = new List<int>(2);
        await foreach (var value in stream.WithCancellation(stop))
            values.Add(value);
        return values;
    }

    private sealed class Harness(ISharpLinkServer server, ISharpLinkClient client, ITypedInterceptionService proxy,
        CancellationTokenSource guard) : IAsyncDisposable
    {
        internal ISharpLinkServer Server => server;
        internal ITypedInterceptionService Client => proxy;
        internal CancellationToken Stop => guard.Token;

        internal static async Task<Harness> StartAsync(TypedInterceptionService service, bool sharedMemory, bool callLifetime = false)
        {
            var builder = SharpLinkServerBuilder.Create().DisableAutomaticServiceRegistration()
                .UseAuthenticator(SharpLinkAuthenticator.CreateServer(static (_, _) => ValueTask.FromResult(
                    SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("typed-test")))))
                .RequireAuthentication();
            if (callLifetime)
                builder.ReplaceService<ITypedInterceptionService>(_ => service, SharpLinkServiceLifetime.Call);
            else
                builder.ReplaceService<ITypedInterceptionService>(service);
            var dial = SharpClientBuilder.Create().UseRequestTimeout()
                .UseAuthenticator(SharpLinkAuthenticator.CreateClient(static _ =>
                    ValueTask.FromResult<ReadOnlyMemory<byte>>(new byte[] { 1 })));
            if (sharedMemory)
            {
                var name = $"SharpLink-Typed-{Guid.NewGuid():N}";
                builder.UseSharedMemory(name);
                dial.UseSharedMemory(name);
            }
            else
            {
                builder.UseTcp(0, IPAddress.Loopback);
                dial.UseTcp("127.0.0.1", ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port);
            }

            var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var server = builder.Build();
            var client = dial.Build();
            try
            {
                await server.StartAsync(guard.Token);
                await client.ConnectAsync(guard.Token);
                var proxy = client.CreateProxy<ITypedInterceptionService>(new RpcProxyOptions
                {
                    Metadata = new SharpLinkMetadata(new KeyValuePair<string, string>("label", "open"))
                });
                await proxy.PrepareAsync(TimeSpan.FromSeconds(5), guard.Token);
                return new(server, client, proxy.Service, guard);
            }
            catch
            {
                guard.Dispose();
                await client.DisposeAsync();
                await server.DisposeAsync();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            guard.Dispose();
            await client.DisposeAsync();
            await server.DisposeAsync();
        }
    }
}

[RpcContract]
public interface ITypedInterceptionService : IService
{
    [RpcTypedInterception(SharpLinkTypedContextMode.Explicit), NonCancellable]
    ValueTask<int> TransformAsync(int value, string? text, SharpLinkCallContextValue context = default);

    [RpcTypedInterception, NonCancellable]
    Task AckAsync();

    [RpcTypedInterception, Oneway, NonCancellable]
    ValueTask NotifyAsync(int value);

    [RpcTypedInterception, Oneway]
    ValueTask NotifyUploadAsync(IAsyncEnumerable<int> input, CancellationToken cancellationToken);

    [NonCancellable]
    ValueTask<int> DirectAsync();

    [RpcTypedInterception, NonCancellable]
    Task<int> PluginAsync();

    [RpcTypedInterception, NonCancellable]
    ValueTask<int> PendingAsync(int id, SharpLinkCallContextSnapshot? context = null);

    [RpcTypedInterception]
    ValueTask<int> UploadAsync(bool skip, IAsyncEnumerable<int> input, CancellationToken cancellationToken);

    [RpcTypedInterception(SharpLinkTypedContextMode.Explicit)]
    IAsyncEnumerable<int> DownloadAsync(int count, CancellationToken cancellationToken, SharpLinkCallContextValue context = default);

    [RpcTypedInterception]
    IAsyncEnumerable<int> ExchangeAsync(IAsyncEnumerable<int> input, CancellationToken cancellationToken);
}

[RpcService]
public sealed class TypedInterceptionService : ITypedInterceptionService, IAsyncDisposable
{
    private readonly AsyncLocal<string?> _handlerContext = new();
    internal readonly PendingSource Pending;
    internal int TransformEntries, Acks, Notifications, Uploads, DisposeCount, DirectEntries, PluginEntries;
    internal TaskCompletionSource<int> OneWayInputSeen { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal bool HoldDisposal { get; init; }
    internal bool RequireExplicitTransform { get; init; }
    internal TaskCompletionSource DisposeEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource DisposeRelease { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async ValueTask DisposeAsync()
    {
        Interlocked.Increment(ref DisposeCount);
        DisposeEntered.TrySetResult();
        if (HoldDisposal)
            await DisposeRelease.Task.ConfigureAwait(false);
    }

    public TypedInterceptionService() => Pending = new PendingSource(() => _handlerContext.Value == "handler");

    public ValueTask<int> TransformAsync(int value, string? text, SharpLinkCallContextValue context = default)
    {
        if (RequireExplicitTransform && (SharpLinkCallContext.Current is not null ||
            context.Authentication?.Subject != "typed-test" || context.Metadata?[0].Value != "open"))
            throw new InvalidOperationException("unexpected ambient or explicit facts in the direct handler");
        Interlocked.Increment(ref TransformEntries);
        return ValueTask.FromResult(value + (text?.Length ?? 0));
    }

    public Task AckAsync()
    {
        Interlocked.Increment(ref Acks);
        return Task.CompletedTask;
    }

    public ValueTask NotifyAsync(int value)
    {
        Interlocked.Increment(ref Notifications);
        return ValueTask.CompletedTask;
    }

    public async ValueTask NotifyUploadAsync(IAsyncEnumerable<int> input, CancellationToken cancellationToken)
        => OneWayInputSeen.TrySetResult(await SumInputAsync(input, cancellationToken));

    public Task<int> PluginAsync()
    {
        Interlocked.Increment(ref PluginEntries);
        return Task.FromResult(8);
    }

    public ValueTask<int> DirectAsync()
    {
        Interlocked.Increment(ref DirectEntries);
        return ValueTask.FromResult(17);
    }

    public ValueTask<int> PendingAsync(int id, SharpLinkCallContextSnapshot? context = null)
    {
        if (context?.Authentication?.Subject != "typed-test" || !ReferenceEquals(context, SharpLinkCallContext.Current))
            throw new InvalidOperationException("the original ambient handler context was lost");
        _handlerContext.Value = "handler";
        return Pending.Value;
    }

    public async ValueTask<int> UploadAsync(bool skip, IAsyncEnumerable<int> input, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref Uploads);
        return await SumInputAsync(input, cancellationToken);
    }

    private static async ValueTask<int> SumInputAsync(IAsyncEnumerable<int> input, CancellationToken cancellationToken)
    {
        int sum = 0;
        await foreach (var value in input.WithCancellation(cancellationToken))
            sum += value;
        return sum;
    }

    public async IAsyncEnumerable<int> DownloadAsync(int count, [EnumeratorCancellation] CancellationToken cancellationToken,
        SharpLinkCallContextValue context = default)
    {
        if (SharpLinkCallContext.Current is not null || context.Authentication?.Subject != "typed-test")
            throw new InvalidOperationException("unexpected ambient or explicit facts on iterator entry");
        await Task.Yield();
        cancellationToken.ThrowIfCancellationRequested();
        if (SharpLinkCallContext.Current is not null || context.Metadata?[0].Value != "open")
            throw new InvalidOperationException("unexpected ambient or explicit facts after iterator suspension");
        yield return count;
    }

    public async IAsyncEnumerable<int> ExchangeAsync(IAsyncEnumerable<int> input,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var value in input.WithCancellation(cancellationToken))
            yield return value;
    }

    internal sealed class PendingSource(Func<bool> contextIsCorrect) : IValueTaskSource<int>
    {
        private ManualResetValueTaskSourceCore<int> _core = new() { RunContinuationsAsynchronously = true };
        private int _published;
        internal int Consumed;
        internal TaskCompletionSource Registered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal ValueTask<int> Value => new(this, _core.Version);

        public int GetResult(short token)
        {
            if (Interlocked.Increment(ref Consumed) != 1 || !contextIsCorrect())
                throw new InvalidOperationException("typed handler result was consumed twice or under a different ExecutionContext");
            return _core.GetResult(token);
        }

        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token,
            ValueTaskSourceOnCompletedFlags flags)
        {
            _core.OnCompleted(continuation, state, token, flags);
            Registered.TrySetResult();
        }

        internal void Publish(Exception? error = null)
        {
            if (Interlocked.Exchange(ref _published, 1) != 0) return;
            if (error is null) _core.SetResult(10);
            else _core.SetException(error);
        }
    }
}
