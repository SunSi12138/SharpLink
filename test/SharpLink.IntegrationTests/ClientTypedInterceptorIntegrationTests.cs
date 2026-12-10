using System.Diagnostics.Metrics;
using System.Runtime.Loader;
using System.Threading.Tasks.Sources;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed class ClientTypedInterceptorIntegrationTests
{
    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task GeneratedEndpointsRunTypedOnBothSides(bool sharedMemory, bool mixed)
    {
        var service = new TypedInterceptionService();
        await using var harness = await Harness<ITypedInterceptionService>.StartAsync(service, sharedMemory);
        var proxy = harness.Proxy;
        var server = harness.Server;
        if (mixed)
            harness.ReplaceLegacy(new LegacyGate(deny: false));
        var releasedOutput = default(IAsyncEnumerable<int>);
        var selectedOutputs = 0;
        var sourceEnumerations = 0;
        var seen = new List<string?>();
        SharpLinkTypedCallFacts before = default;
        SharpLinkTypedClientOptions expired = default;

        Server(server, ITypedInterceptionServiceSharpLinkMethods.TransformAsync, async (call, next) =>
        {
            Check(!call.TryGetClientOptions(out _), "Server unexpectedly got writable Client options");
            Check(call.Facts.Context.Authentication?.Subject == "typed-test", "the Client replaced server authentication");
            seen.Add(call.Facts.Context.Metadata?[0].Value);
            return 1000 + await next.InvokeAsync(new(call.Request.value + 100, call.Request.text)).ConfigureAwait(false);
        });
        harness.Set(ITypedInterceptionServiceSharpLinkMethods.TransformAsync, async (call, next) =>
        {
            before = call.Facts;
            Check(before.Context.GetRemainingDeadline() is { } remaining && remaining > TimeSpan.Zero &&
                before.Context.SessionId is null && before.Context.Authentication is null, "wrong outbound call facts");
            Check(call.TryGetClientOptions(out var options), "missing writable Client options");
            expired = options;
            var value = call.Request.value;
            Check(call.Request.value == value, "rereading request changed the stage's snapshot");
            if (value == 2)
                options.SetMetadata(Metadata("changed"));
            else if (value == 3)
                options.SetMetadata(null);
            var response = await next.InvokeAsync(new(value + 10, call.Request.text)).ConfigureAwait(false);
            ExpectInvalid(() => options.SetMetadata(Metadata("too late")));
            return 10000 + response;
        });
        Check(await proxy.TransformAsync(1, "ab") == 11113, "Client/Server payload or result rewrite did not compose");
        Check(await proxy.TransformAsync(2, null) == 11112, "replacement metadata call lost typed payload");
        Check(await proxy.TransformAsync(3, null) == 11113, "cleared metadata call lost typed payload");
        Check(seen.SequenceEqual(new string?[] { "open", "changed", null }) && before.Context.Metadata?[0].Value == "open",
            "metadata preserve/replace/clear or retained facts changed");
        ExpectInvalid(() => expired.SetMetadata(null));

        harness.Set(ITypedInterceptionServiceSharpLinkMethods.AckAsync,
            static (_, _) => ValueTask.FromResult(default(SharpLinkTypedNoResult)));
        await proxy.AckAsync();
        Check(service.Acks == 0, "local ACK short circuit reached the wire");
        harness.Set(ITypedInterceptionServiceSharpLinkMethods.AckAsync, static (_, next) => next.InvokeAsync());
        await proxy.AckAsync();
        Check(service.Acks == 1, "ACK next did not await the real completion");

        harness.Set(ITypedInterceptionServiceSharpLinkMethods.NotifyAsync,
            static (_, _) => ValueTask.FromResult(default(SharpLinkTypedNoResult)));
        await proxy.NotifyAsync(5);
        Check(service.Notifications == 0, "OneWay short circuit reached the server");
        var notification = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Server(server, ITypedInterceptionServiceSharpLinkMethods.NotifyAsync, async (call, next) =>
        {
            Check(call.Request.value == 6, "OneWay replacement did not reach the server");
            var result = await next.InvokeAsync().ConfigureAwait(false);
            notification.TrySetResult();
            return result;
        });
        harness.Set(ITypedInterceptionServiceSharpLinkMethods.NotifyAsync,
            static (call, next) => next.InvokeAsync(new(call.Request.value + 1)));
        await proxy.NotifyAsync(5);
        await notification.Task.WaitAsync(harness.Stop);
        Check(service.Notifications == 1, "OneWay did not dispatch exactly one real notification");
        harness.Set(ITypedInterceptionServiceSharpLinkMethods.NotifyUploadAsync, static (_, next) => next.InvokeAsync());
        await proxy.NotifyUploadAsync(Counted(8, 5), harness.Stop);
        Check(await service.OneWayInputSeen.Task.WaitAsync(harness.Stop) == 13 && sourceEnumerations == 1,
            "OneWay next did not retain its physical input writer");

        Server(server, ITypedInterceptionServiceSharpLinkMethods.UploadAsync,
            static async (_, next) => 100 + await next.InvokeAsync().ConfigureAwait(false));
        harness.Set(ITypedInterceptionServiceSharpLinkMethods.UploadAsync,
            static async (call, next) => call.Request.skip ? 41 : 10 + await next.InvokeAsync().ConfigureAwait(false));
        Check(await proxy.UploadAsync(true, Counted(3, 4), harness.Stop) == 41 &&
              sourceEnumerations == 1 && service.Uploads == 0, "local upload short consumed original input");
        Check(await proxy.UploadAsync(false, Counted(3, 4), harness.Stop) == 117 &&
              sourceEnumerations == 2 && service.Uploads == 1, "real upload did not complete through both stages");

        Server(server, ITypedInterceptionServiceSharpLinkMethods.DownloadAsync, (call, next) =>
        {
            Interlocked.Increment(ref selectedOutputs);
            return next.InvokeAsync(new(call.Request.count + 100));
        });
        harness.Set(ITypedInterceptionServiceSharpLinkMethods.DownloadAsync, async (call, next) =>
        {
            var inner = await next.InvokeAsync(new(call.Request.count + 10)).ConfigureAwait(false);
            if (call.Request.count != 1)
                return inner;
            releasedOutput = inner;
            return Counted(20, 30);
        });
        Check((await CollectAsync(proxy.DownloadAsync(1, harness.Stop), harness.Stop)).SequenceEqual([20, 30]) &&
            selectedOutputs == 0, "replacing the selected stream started a dispatcher");
        try
        {
            _ = await CollectAsync(releasedOutput!, harness.Stop);
            throw new InvalidOperationException("abandoned downstream stream started after the call was done");
        }
        catch (OperationCanceledException) { }
        Check((await CollectAsync(proxy.DownloadAsync(2, harness.Stop), harness.Stop)).SequenceEqual([112]) &&
            selectedOutputs == 1, "real server-stream replacement did not reach both stages");

        harness.Set(ITypedInterceptionServiceSharpLinkMethods.ExchangeAsync,
            static (_, next) => next.InvokeAsync());
        Server(server, ITypedInterceptionServiceSharpLinkMethods.ExchangeAsync, static (_, next) => next.InvokeAsync());
        Check((await CollectAsync(proxy.ExchangeAsync(Counted(6, 7), harness.Stop), harness.Stop)).SequenceEqual([6, 7]),
            "duplex did not retain its writer and reader");
        Check(await proxy.TransformAsync(1, null) == 11111, "existing registration failed after stream drain");

        async IAsyncEnumerable<int> Counted(int a, int b)
        {
            Interlocked.Increment(ref sourceEnumerations);
            yield return a;
            await Task.Yield();
            yield return b;
        }
    }

    [Test]
    public async Task ActualPendingSourceKeepsItsCapturedClientAndServerStages()
    {
        var service = new TypedInterceptionService();
        await using var harness = await Harness<ITypedInterceptionService>.StartAsync(service, false);
        var firstGeneration = 0;
        var laterGeneration = 0;
        Action? stale = null;
        var pending = ITypedInterceptionServiceSharpLinkMethods.PendingAsync;
        Server(harness.Server, pending, static async (_, next) => 100 + await next.InvokeAsync().ConfigureAwait(false));
        harness.Set(pending, async (call, next) =>
        {
            Interlocked.Increment(ref firstGeneration);
            stale = () => _ = next.InvokeAsync();
            var result = await next.InvokeAsync(new(call.Request.id + 10)).ConfigureAwait(false);
            ExpectInvalid(stale);
            return result + 1000;
        });

        var old = harness.Proxy.PendingAsync(1).AsTask();
        try
        {
            await service.Pending.Registered.Task.WaitAsync(harness.Stop);
            Check(!old.IsCompleted, "old call did not suspend in the real service");
            harness.Set(pending, (call, _) =>
            {
                Interlocked.Increment(ref laterGeneration);
                Check(call.Request.id == 2, "new call did not read its own request");
                return ValueTask.FromResult(22);
            });
            Check(await harness.Proxy.PendingAsync(2) == 22 && !old.IsCompleted, "replacement affected the old RPC");
        }
        finally { service.Pending.Publish(); }

        Check(await old.WaitAsync(harness.Stop) == 1110 && service.Pending.Consumed == 1 &&
            firstGeneration == 1 && laterGeneration == 1, "wrong generation or duplicate physical consumption");
        ExpectInvalid(stale!);
    }

    [Test]
    [NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RejectedObserverCompletesLateMeterAndReleasesAbandonedOrLateReadResult(bool cancel)
    {
        var service = new TypedInterceptionService();
        await using var harness = await Harness<ITypedInterceptionService>.StartAsync(service, false, untimed: true);
        var method = ITypedInterceptionServiceSharpLinkMethods.PendingAsync;
        var active = (ISharpLinkClientDrainInspector)harness.Client;
        var source = new HeldResult();
        var context = new AsyncLocal<string?> { Value = "caller" };
        var decisions = 0;
        using var listener = RejectClientActivities(() => Interlocked.Increment(ref decisions));
        using var cancellation = new CancellationTokenSource();
        harness.Set(method, (call, _) =>
        {
            Check(!call.Facts.Context.HasDeadline, "expected the untimed root");
            context.Value = "application";
            return source.Value;
        });

        var pending = harness.Proxy.PendingAsync(1);
        var published = false;
        try
        {
            await source.Registered.Task.WaitAsync(harness.Stop);
            Check(!pending.IsCompleted && context.Value == "caller" && decisions == 1 &&
                  source.Consumptions == 0 && active.ActiveCallCount == 1, "wrong launch boundary");
            harness.Set(method, static (_, _) => ValueTask.FromResult(81));
            listener.Dispose();

            // The Meter is attached after the original call reached its pending source.
            var terminal = new TaskCompletionSource<(string Instrument, string? Context, int Active, int Consumed)>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            using var meter = new MeterListener();
            meter.InstrumentPublished = static (instrument, self) =>
            {
                if (instrument.Meter.Name == "SharpLink" && instrument.Name is "sharplink.calls.completed" or "sharplink.calls.failed")
                    self.EnableMeasurementEvents(instrument);
            };
            var reports = 0;
            meter.SetMeasurementEventCallback<long>((instrument, _, tags, _) =>
            {
                var clientSide = false;
                var rightMethod = false;
                foreach (var tag in tags)
                {
                    if (tag.Key == "rpc.side") clientSide = tag.Value is "client";
                    if (tag.Key == "rpc.sharplink.method_id") rightMethod = tag.Value is long id && id == method.Descriptor.MethodId;
                }
                if (!clientSide || !rightMethod)
                    return;
                Interlocked.Increment(ref reports);
                terminal.TrySetResult((instrument.Name, context.Value, active.ActiveCallCount, source.Consumptions));
            });
            meter.Start();
            if (cancel)
            {
                cancellation.Cancel();
                source.PublishFailure(new OperationCanceledException(cancellation.Token));
            }
            else
                source.Publish(61);
            published = true;

            var result = await terminal.Task.WaitAsync(harness.Stop);
            await WaitUntilAsync(() => pending.IsCompleted && active.ActiveCallCount == 0, harness.Stop);
            Check(result.Context == "caller" && result.Active == 1 && result.Consumed == 1 &&
                  result.Instrument == (cancel ? "sharplink.calls.failed" : "sharplink.calls.completed") &&
                  reports == 1 && source.Consumptions == 1, "wrong observation context, order or count");

            // Success is deliberately not consumed. Cancellation is first read after completion.
            if (cancel)
            {
                try
                {
                    _ = pending.GetAwaiter().GetResult();
                    throw new InvalidOperationException("the late cancellation was lost");
                }
                catch (OperationCanceledException error) when (error.CancellationToken == cancellation.Token) { }
            }
            meter.Dispose();
            Check(await harness.Proxy.PendingAsync(2) == 81 && service.Pending.Consumed == 0,
                "replacement did not apply to the next RPC");
        }
        finally
        {
            if (!published)
                source.Publish(61);
        }
    }

    private static ActivityListener RejectClientActivities(Action mark)
    {
        var listener = new ActivityListener
        {
            ShouldListenTo = static source => source.Name == "SharpLink.Client",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) =>
            {
                mark();
                return ActivitySamplingResult.None;
            },
            SampleUsingParentId = (ref ActivityCreationOptions<string> _) =>
            {
                mark();
                return ActivitySamplingResult.None;
            }
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }

    private static async Task WaitUntilAsync(Func<bool> done, CancellationToken ct)
    {
        while (!done())
            await Task.Delay(5, ct).ConfigureAwait(false);
    }

    [Test]
    public async Task AbandonedPendingNextFailsButStillConsumesTheOriginalSource()
    {
        await using var harness = await Harness<ITypedInterceptionService>.StartAsync(new TypedInterceptionService(), false);
        var source = new HeldResult();
        var method = ITypedInterceptionServiceSharpLinkMethods.PendingAsync;
        harness.Set(method,
            static (call, next) =>
            {
                _ = next.InvokeAsync();
                return ValueTask.FromResult(-1);
            },
            (_, _) => source.Value);
        var failed = harness.Proxy.PendingAsync(1).AsTask();
        try
        {
            await source.Registered.Task.WaitAsync(harness.Stop);
            try
            {
                _ = await failed.WaitAsync(harness.Stop);
                throw new InvalidOperationException("abandoning a live next returned success");
            }
            catch (InvalidOperationException error) when (error.Message == "An interceptor returned before its typed next completed.") { }
            Check(!source.Consumed.Task.IsCompleted, "source was consumed early");
            harness.Set(method, static (_, _) => ValueTask.FromResult(73));
            Check(await harness.Proxy.PendingAsync(2) == 73, "abandoned source intercepted a new invocation");
        }
        finally { source.Publish(55); }
        await source.Consumed.Task.WaitAsync(harness.Stop);
        Check(source.Consumptions == 1 && await harness.Proxy.TransformAsync(2, null) == 2,
            "original source did not drain independently of new and ordinary calls");
    }

    [Test]
    public async Task ReplacingEitherLayerDoesNotBypassOrRemoveTheOther()
    {
        var service = new TypedInterceptionService();
        await using var harness = await Harness<ITypedInterceptionService>.StartAsync(service, false);
        var typedEntries = 0;
        var typed = ITypedInterceptionServiceSharpLinkMethods.TransformAsync;
        harness.ReplaceLegacy(new LegacyGate(deny: true));
        harness.Set(typed, (_, _) =>
        {
            Interlocked.Increment(ref typedEntries);
            return ValueTask.FromResult(81);
        });
        try
        {
            _ = await harness.Proxy.TransformAsync(2, "rpc");
            throw new InvalidOperationException("typed publication bypassed the legacy gate");
        }
        catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.AuthorizationDenied) { }
        Check(typedEntries == 0 && service.TransformEntries == 0, "denied call reached a downstream stage");

        var pass = new LegacyGate(deny: false);
        harness.ReplaceLegacy(pass);
        Check(await harness.Proxy.TransformAsync(2, "rpc") == 81 && typedEntries == 1 && pass.Entries == 1 &&
              service.TransformEntries == 0, "legacy replacement removed typed configuration or skipped the outer stage");

        harness.Remove(typed);
        Check(await harness.Proxy.TransformAsync(2, "rpc") == 5 && typedEntries == 1 && pass.Entries == 2 &&
              service.TransformEntries == 1, "removing typed stages removed the legacy interceptor");
    }

    [Test]
    [NotInParallel]
    public async Task ReplacedCollectibleClientStageUnloadsAfterItsSuspendedInvocation()
    {
        var service = new TypedInterceptionService();
        await using var harness = await Harness<ITypedInterceptionService>.StartAsync(service, false, untimed: true);
        using var listener = RejectClientActivities(static () => { });
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        AssemblyLoadContext? load = InstallCollectibleClientStage(harness.Client, entered, resume.Task);
        var call = harness.Proxy.PluginAsync();
        try
        {
            await entered.Task.WaitAsync(harness.Stop);
            Check(!call.IsCompleted, "the collectible stage did not genuinely suspend");
            harness.Set(ITypedInterceptionServiceSharpLinkMethods.PluginAsync, static (_, _) => ValueTask.FromResult(91));
            var weak = BeginUnload(ref load);
            Check(await harness.Proxy.PluginAsync() == 91 && weak.IsAlive && service.PluginEntries == 0,
                "changing generation reused or released the pending plugin too early");
            resume.TrySetResult();
            await WaitUntilAsync(() => call.IsCompleted, harness.Stop);
            Check(service.PluginEntries == 1,
                "retired plugin did not run its own next once");
            for (var attempt = 0; attempt < 25 && weak.IsAlive; attempt++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                if (weak.IsAlive)
                    await Task.Delay(25, harness.Stop);
            }
            Check(!weak.IsAlive, "a retired Client interceptor was retained by the runtime");
            Check(call.GetAwaiter().GetResult() == 9, "late read after ALC unload lost the old result");
            GC.KeepAlive(harness.Client);
        }
        finally
        {
            resume.TrySetResult();
            load?.Unload();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static AssemblyLoadContext InstallCollectibleClientStage(
        ISharpLinkClient client, TaskCompletionSource entered, Task resume)
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        var configuration = root.Parent?.Name ?? throw new DirectoryNotFoundException("Missing test configuration.");
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Sharplink.slnx")))
            root = root.Parent;
        if (root is null)
            throw new DirectoryNotFoundException("Missing DynamicServices fixture workspace.");
        var bin = Path.Combine(root.FullName, "test", "SharpLink.DynamicServices", "bin", configuration, "net10.0");
        var load = new AssemblyLoadContext("typed-client-stage", isCollectible: true);
        try
        {
            _ = load.LoadFromAssemblyPath(Path.Combine(bin, "SharpLink.DynamicPlugin.Contracts.dll"));
            var type = load.LoadFromAssemblyPath(Path.Combine(bin, "SharpLink.DynamicPlugin.Services.dll"))
                .GetType("SharpLink.DynamicPlugin.TypedInterceptorFixture", throwOnError: true)!;
            var stage = (ISharpLinkTypedInterceptor<RpcEmptyRequest, int>)Activator.CreateInstance(type, entered, resume)!;
            var result = client.TryReplaceTypedInterceptors(client.GetLocalContract<ITypedInterceptionService>(),
                ITypedInterceptionServiceSharpLinkMethods.PluginAsync, [stage]);
            Check(result.Succeeded, result.Message ?? "could not publish the collectible stage");
            return load;
        }
        catch
        {
            load.Unload();
            throw;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference BeginUnload(ref AssemblyLoadContext? context)
    {
        var load = context ?? throw new InvalidOperationException("Missing collectible context.");
        var weak = new WeakReference(load);
        context = null;
        load.Unload();
        return weak;
    }

    [Test]
    public async Task TypedChildUsesExplicitAndAmbientParentDeadlinesWithoutCopyingIdentity()
    {
        var service = new TypedClientChildProbe();
        await using var harness = await Harness<ITypedClientChildProbe>.StartAsync(service, false);
        var local = harness.Client.GetLocalContract<ITypedClientChildProbe>();
        var childOptions = new RpcProxyOptions { Metadata = Metadata("child") };
        var channel = harness.Client.CreateContractChannel(local, childOptions);
        var nestedProxy = harness.Client.CreateProxy<ITypedClientChildProbe>(childOptions);
        await channel.PrepareAsync(TimeSpan.FromSeconds(5), harness.Stop);
        await nestedProxy.PrepareAsync(TimeSpan.FromSeconds(5), harness.Stop);
        Server(harness.Server, ITypedClientChildProbeSharpLinkMethods.ExplicitParentAsync, static (_, next) => next.InvokeAsync());
        Server(harness.Server, ITypedClientChildProbeSharpLinkMethods.AmbientParentAsync, static (_, next) => next.InvokeAsync());
        var child = ITypedClientChildProbeSharpLinkMethods.ChildAsync;
        service.InvokeChild = (context, explicitParent) =>
        {
            if (explicitParent)
            {
                Check(SharpLinkCallContext.Current is null && context.SessionId is not null,
                    "an explicit parent unexpectedly depended on ambient context");
                return channel.InvokeChildUnaryAsync(child.Descriptor, default(RpcEmptyRequest),
                    RpcEmptyRequestCodec.Instance, channel.RuntimeContext.Codecs.GetCodec<int>(), in context);
            }

            Check(SharpLinkCallContext.Current is not null, "the ambient parent was not installed");
            return nestedProxy.Service.ChildAsync();
        };

        var childStages = 0;
        harness.Set(child, (call, next) =>
        {
            var facts = call.Facts.Context;
            Check(facts.SessionId is null && facts.Authentication is null && facts.Metadata?[0].Value == "child",
                "nested Client inherited identity or parent metadata");
            Check(facts.GetRemainingDeadline() is { } remaining &&
                remaining > TimeSpan.Zero && remaining <= TimeSpan.FromSeconds(5), "child ignored the parent budget");
            Interlocked.Increment(ref childStages);
            return next.InvokeAsync();
        });

        Check(await harness.Proxy.ExplicitParentAsync() == 19 && await harness.Proxy.AmbientParentAsync() == 19 &&
            childStages == 2, "one nested path did not execute its typed Client stage");
    }

    [Test]
    public async Task ExpiredLocalOutputDrainsPendingMoveBeforeDisposing()
    {
        var clock = new ManualTimeProvider();
        await using var harness = await Harness<ITypedClientOutputProbe>.StartAsync(new TypedClientOutputProbe(),
            sharedMemory: false, clock);
        var stream = new HeldOutput();
        harness.Set(ITypedClientOutputProbeSharpLinkMethods.GetAsync,
            (_, _) => ValueTask.FromResult<IAsyncEnumerable<int>>(stream));
        await using var reader = harness.Proxy.GetAsync(harness.Stop).GetAsyncEnumerator();
        var move = reader.MoveNextAsync().AsTask();
        try
        {
            await stream.Entered.Task.WaitAsync(harness.Stop);
            clock.Advance(TimeSpan.FromSeconds(5));
            try
            {
                _ = await move.WaitAsync(harness.Stop);
                throw new InvalidOperationException("frozen output deadline did not win");
            }
            catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.DeadlineExceeded) { }
            Check(!stream.Disposed.Task.IsCompleted, "Dispose ran while the user MoveNext was pending");
        }
        finally { stream.Publish.TrySetResult(false); }
        await stream.Disposed.Task.WaitAsync(harness.Stop);
    }

    private static async Task<List<int>> CollectAsync(IAsyncEnumerable<int> stream, CancellationToken ct)
    {
        var result = new List<int>();
        await foreach (var item in stream.WithCancellation(ct))
            result.Add(item);
        return result;
    }

    private static SharpLinkMetadata Metadata(string text) => new(new KeyValuePair<string, string>("label", text));

    private static void Server<TRequest, TResult>(ISharpLinkServer server, SharpLinkTypedMethod<TRequest, TResult> method,
        Stage<TRequest, TResult> stage)
    {
        var result = server.TryReplaceTypedInterceptors(method, [new Callback<TRequest, TResult>(stage)]);
        Check(result.Succeeded, result.Message ?? "typed Server publication failed");
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    private static void ExpectInvalid(Action action)
    {
        try { action(); }
        catch (InvalidOperationException) { return; }
        throw new InvalidOperationException("the stage accepted an expired or repeated operation");
    }

    private delegate ValueTask<TResult> Stage<TRequest, TResult>(
        SharpLinkTypedInvocation<TRequest, TResult> invocation, SharpLinkTypedNext<TRequest, TResult> next);

    private sealed class Callback<TRequest, TResult>(Stage<TRequest, TResult> stage) : ISharpLinkTypedInterceptor<TRequest, TResult>
    {
        public ValueTask<TResult> InvokeAsync(SharpLinkTypedInvocation<TRequest, TResult> invocation,
            SharpLinkTypedNext<TRequest, TResult> next) => stage(invocation, next);
    }

    private sealed class LegacyGate(bool deny) : ISharpLinkClientInterceptor
    {
        internal int Entries;
        public ValueTask<SharpLinkClientInvocationResult> InvokeAsync(
            SharpLinkClientInvocationContext invocation, SharpLinkClientInvocationDelegate next)
        {
            Interlocked.Increment(ref Entries);
            if (deny)
                throw new SharpLinkException(SharpLinkErrorCode.AuthorizationDenied, "legacy denied this call");
            return next(invocation);
        }
    }

    private sealed class HeldResult : IValueTaskSource<int>
    {
        private ManualResetValueTaskSourceCore<int> _source = new() { RunContinuationsAsynchronously = true };
        internal TaskCompletionSource Registered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Consumed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Consumptions;
        internal ValueTask<int> Value => new(this, _source.Version);
        internal void Publish(int value) => _source.SetResult(value);
        internal void PublishFailure(Exception error) => _source.SetException(error);
        public ValueTaskSourceStatus GetStatus(short token) => _source.GetStatus(token);
        public int GetResult(short token)
        {
            Check(Interlocked.Increment(ref Consumptions) == 1, "repeated physical consumption");
            try { return _source.GetResult(token); }
            finally { Consumed.TrySetResult(); }
        }
        public void OnCompleted(Action<object?> callback, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            _source.OnCompleted(callback, state, token, flags);
            Registered.TrySetResult();
        }
    }

    private sealed class HeldOutput : IAsyncEnumerable<int>, IAsyncEnumerator<int>
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<bool> Publish { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Current => throw new InvalidOperationException();
        public IAsyncEnumerator<int> GetAsyncEnumerator(CancellationToken cancellationToken = default) => this;
        public ValueTask<bool> MoveNextAsync()
        {
            Entered.TrySetResult();
            return new(Publish.Task);
        }
        public ValueTask DisposeAsync()
        {
            Check(Publish.Task.IsCompleted && Disposed.TrySetResult(), "overlapping or repeated iterator disposal");
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Harness<TContract>(ISharpLinkServer server, ISharpLinkClient client, TContract proxy,
        RpcLocalContract local, CancellationTokenSource stop) : IAsyncDisposable where TContract : class, IService
    {
        internal ISharpLinkServer Server => server;
        internal ISharpLinkClient Client => client;
        internal TContract Proxy => proxy;
        internal CancellationToken Stop => stop.Token;

        internal void ReplaceLegacy(params ISharpLinkClientInterceptor[] stages) => client.ReplaceInterceptors(stages);

        internal void Remove<TRequest, TResult>(SharpLinkTypedMethod<TRequest, TResult> method)
        {
            var result = client.TryReplaceTypedInterceptors(local, method, []);
            Check(result.Succeeded, result.Message ?? "typed removal failed");
        }

        internal void Set<TRequest, TResult>(SharpLinkTypedMethod<TRequest, TResult> method, params Stage<TRequest, TResult>[] stages)
        {
            var result = client.TryReplaceTypedInterceptors(local, method, stages.Select(static stage => new Callback<TRequest, TResult>(stage)));
            Check(result.Succeeded, result.Message ?? "typed publication failed");
        }

        internal static async Task<Harness<TContract>> StartAsync(TContract service, bool sharedMemory, TimeProvider? clock = null, bool untimed = false)
        {
            var builder = SharpLinkServerBuilder.Create().DisableAutomaticServiceRegistration()
                .ReplaceService<TContract>(service)
                .UseAuthenticator(SharpLinkAuthenticator.CreateServer(static (_, _) => ValueTask.FromResult(
                    SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("typed-test")))))
                .RequireAuthentication();
            var dial = SharpClientBuilder.Create()
                .UseAuthenticator(SharpLinkAuthenticator.CreateClient(static _ =>
                    ValueTask.FromResult<ReadOnlyMemory<byte>>(new byte[] { 1 })));
            if (untimed) dial.DisableRequestTimeout();
            else dial.UseRequestTimeout();
            if (clock is not null)
                dial.UseTimeProvider(clock);

            if (sharedMemory)
            {
                var name = $"SharpLink-TypedClient-{Guid.NewGuid():N}";
                builder.UseSharedMemory(name);
                dial.UseSharedMemory(name);
            }
            else
            {
                builder.UseTcp(0, IPAddress.Loopback);
                dial.UseTcp("127.0.0.1", ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port);
            }

            var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var server = builder.Build();
            var client = dial.Build();
            try
            {
                await server.StartAsync(stop.Token);
                await client.ConnectAsync(stop.Token);
                var proxy = client.CreateProxy<TContract>(new() { Metadata = Metadata("open") });
                await proxy.PrepareAsync(TimeSpan.FromSeconds(5), stop.Token);
                return new(server, client, proxy.Service, client.GetLocalContract<TContract>(), stop);
            }
            catch
            {
                stop.Dispose();
                await client.DisposeAsync();
                await server.DisposeAsync();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            stop.Dispose();
            await client.DisposeAsync();
            await server.DisposeAsync();
        }
    }
}

[RpcContract]
public interface ITypedClientOutputProbe : IService
{
    [RpcTypedInterception, SharpLink.Sdk.Timeout(5)]
    IAsyncEnumerable<int> GetAsync(CancellationToken cancellationToken);
}

[RpcService]
public sealed class TypedClientOutputProbe : ITypedClientOutputProbe
{
    public IAsyncEnumerable<int> GetAsync(CancellationToken cancellationToken)
        => throw new InvalidOperationException("a local short circuit must not dispatch");
}

[RpcContract]
public interface ITypedClientChildProbe : IService
{
    [RpcTypedInterception(SharpLinkTypedContextMode.Explicit), SharpLink.Sdk.Timeout(5), NonCancellable]
    ValueTask<int> ExplicitParentAsync(SharpLinkCallContextValue context = default);
    [RpcTypedInterception, SharpLink.Sdk.Timeout(5), NonCancellable]
    ValueTask<int> AmbientParentAsync();
    [RpcTypedInterception, SharpLink.Sdk.Timeout(30), NonCancellable]
    ValueTask<int> ChildAsync(SharpLinkCallContextValue context = default);
}

[RpcService]
public sealed class TypedClientChildProbe : ITypedClientChildProbe
{
    internal Func<SharpLinkCallContextValue, bool, ValueTask<int>>? InvokeChild { get; set; }
    public ValueTask<int> ExplicitParentAsync(SharpLinkCallContextValue context = default) => InvokeChild!(context, true);
    public ValueTask<int> AmbientParentAsync() => InvokeChild!(default, false);
    public ValueTask<int> ChildAsync(SharpLinkCallContextValue context = default)
    {
        if (context.Authentication?.Subject != "typed-test" || context.Metadata?[0].Value != "child" ||
            context.GetRemainingDeadline() is not { } remaining || remaining > TimeSpan.FromSeconds(5))
            throw new InvalidOperationException("wrong identity, metadata or deadline on the nested server call");
        return ValueTask.FromResult(19);
    }
}
