using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class DynamicEndpointIntegrationTests
{
    private static readonly SharpLinkReconnectPolicy RefillPolicy =
        new(TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(1), 1, 1, 1, TimeSpan.Zero);

    // During a staged bind the test may hold client time still. Use the same
    // clock on those servers so a real-time heartbeat cannot evict the peer.
    private static async Task PublishAdditionAsync(ControllableResolver resolver, ManualTimeProvider clock,
        SharpLinkEndpointSnapshot snapshot)
    {
        // Resolver additions use the reconnect delay before the new Session can bind.
        var due = clock.GetTimestamp() + RefillPolicy.InitialDelay.Ticks;
        await resolver.PublishAndWaitAsync(snapshot);
        await WaitUntilAsync(() => clock.HasActiveTimerAt(due), TimeSpan.FromSeconds(4));
        clock.Advance(RefillPolicy.InitialDelay);
    }

    [Test]
    [NotInParallel]
    public async Task AutoPrepareShouldIsolateContractFailuresAndBackoff()
    {
        var clock = new ManualTimeProvider();
        await using var first = await TcpServerScope.StartAsync("first", clock);
        await using var second = await TcpServerScope.StartAsync("second", clock);
        var initial = Endpoint("first", first.Port, "blue");
        var resolver = new ControllableResolver(new SharpLinkEndpointSnapshot(1, [initial]));
        // Start with no handshake grants so the automatic preparation worker
        // owns each new binding, including rollback and retry.
        await using var client = SharpLinkClientBuilder.Create().DisableRequestTimeout().UseTimeProvider(clock)
            .UseReconnectPolicy(RefillPolicy)
            .DisableImplicitContractBinding()
            .UseEndpointResolver(resolver, SharpLinkTransportFactories.Sockets())
            .UseEndpointSelector(new IdSelector("second"))
            .Build();
        var implementation = (SharpLinkClient)client;
        var timeout = TimeSpan.FromSeconds(5);
        var options = new RpcProxyOptions { BalancePreparedEndpoints = true, AutoPrepareNewConnections = true };
        var incompatible = client.CreateProxy<IConnectionBehaviorService>(options);
        var busy = client.CreateProxy<ITestService>(options);
        await client.ConnectAsync();
        await incompatible.PrepareAsync(timeout);
        await busy.PrepareAsync(timeout);

        var rejected = 0;
        var attempts = 0;
        var recovered = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        var a = implementation.GetAutomaticSiteForTesting<IConnectionBehaviorService>()!;
        var b = implementation.GetAutomaticSiteForTesting<ITestService>()!;
        a.BeforePublishingPreparationForTests = (_, _) =>
        {
            Interlocked.Increment(ref rejected);
            throw new SharpLinkException(SharpLinkErrorCode.FailedPrecondition, "incompatible deployment");
        };
        b.BeforePublishingPreparationForTests = (_, _) =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
                throw new SharpLinkException(SharpLinkErrorCode.ResourceExhausted, "busy binding control");
            recovered.TrySetResult(TimeSpan.FromTicks(clock.GetTimestamp()));
            return ValueTask.CompletedTask;
        };
        await PublishAdditionAsync(resolver, clock, new(2, [initial, Endpoint("second", second.Port, "green")]));
        var delay = TimeSpan.FromMilliseconds(250);
        var due = clock.GetTimestamp() + delay.Ticks;
        await WaitUntilAsync(() => Volatile.Read(ref attempts) > 0 && Volatile.Read(ref rejected) > 0 &&
            implementation.ContractPrepareWaitersForDiagnostics == 0 && clock.HasActiveTimerAt(due), timeout);
        // An unrelated opt-in pulses the shared worker. It must honor B's retry
        // deadline and must not acquire another grant for the unchanged A.
        await client.CreateProxy<ICompressionService>(new RpcProxyOptions { BalancePreparedEndpoints = true })
            .PrepareAsync(timeout).AsTask().WaitAsync(timeout);
        var timers = clock.CreatedTimerCount;
        await client.CreateProxy<ICompressionService>(options).PrepareAsync(timeout).AsTask().WaitAsync(timeout);
        await WaitUntilAsync(() => clock.CreatedTimerCount > timers && clock.HasActiveTimerAt(due), timeout);
        clock.Advance(delay);
        var waited = await recovered.Task.WaitAsync(timeout);
        await WaitUntilAsync(() => implementation.ContractPrepareWaitersForDiagnostics == 0, timeout);
        Ensure(rejected == 1 && attempts == 2 && waited.Ticks == due,
            "one contract waits for a manifest change while another independently backs off");
        Ensure(await incompatible.Service.GetEndpointIdAsync() == "first" && second.OpenBindings == 2,
            "the failed cohort retains its healthy route and rolls back only its own new grant");
        a.BeforePublishingPreparationForTests = null;
        await incompatible.PrepareAsync(timeout);
        Ensure(await incompatible.Service.GetEndpointIdAsync() == "second", "manual recovery bypasses automatic deferral");
    }

    [Test]
    [NotInParallel]
    public async Task AutoPrepareShouldBackOffForTheCohortCapturedAfterAnotherContractWaits()
    {
        var clock = new ManualTimeProvider();
        await using var first = await TcpServerScope.StartAsync("first", clock);
        await using var second = await TcpServerScope.StartAsync("second", clock);
        await using var third = await TcpServerScope.StartAsync("third", clock);
        var one = Endpoint("first", first.Port, "blue");
        var two = Endpoint("second", second.Port, "green");
        var three = Endpoint("third", third.Port, "green");
        var resolver = new ControllableResolver(new SharpLinkEndpointSnapshot(1, [one]));
        await using var client = SharpLinkClientBuilder.Create().DisableRequestTimeout().UseTimeProvider(clock)
            .UseReconnectPolicy(RefillPolicy)
            .DisableImplicitContractBinding()
            .UseEndpointResolver(resolver, SharpLinkTransportFactories.Sockets())
            .UseCluster(options => options.MinReadyEndpoints = 3)
            .Build();
        var implementation = (SharpLinkClient)client;
        var timeout = TimeSpan.FromSeconds(5);
        var options = new RpcProxyOptions { BalancePreparedEndpoints = true, AutoPrepareNewConnections = true };
        await client.ConnectAsync();
        await client.CreateProxy<IConnectionBehaviorService>(options).PrepareAsync(timeout);
        await client.CreateProxy<ITestService>(options).PrepareAsync(timeout);

        // FrozenDictionary order is unspecified. Block whichever contract runs first.
        var leader = 0;
        var leading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retried = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        ValueTask Stage(int contract, CancellationToken token)
        {
            if (Interlocked.CompareExchange(ref leader, contract, 0) == 0)
            {
                leading.TrySetResult();
                return new(release.Task.WaitAsync(token));
            }
            if (contract == leader)
                return ValueTask.CompletedTask;
            if (Interlocked.Increment(ref attempts) == 1)
                throw new SharpLinkException(SharpLinkErrorCode.ResourceExhausted, "busy binding control");
            retried.TrySetResult(clock.GetTimestamp());
            return ValueTask.CompletedTask;
        }
        implementation.GetAutomaticSiteForTesting<IConnectionBehaviorService>()!.BeforePublishingPreparationForTests =
            (_, token) => Stage(1, token);
        implementation.GetAutomaticSiteForTesting<ITestService>()!.BeforePublishingPreparationForTests =
            (_, token) => Stage(2, token);

        await PublishAdditionAsync(resolver, clock, new(2, [one, two]));
        await leading.Task.WaitAsync(timeout);
        await PublishAdditionAsync(resolver, clock, new(3, [one, two, three]));
        await client.WaitForReadinessAsync(3).AsTask().WaitAsync(timeout);
        var delay = TimeSpan.FromMilliseconds(250);
        var due = clock.GetTimestamp() + delay.Ticks;
        release.TrySetResult();
        await WaitUntilAsync(() => retried.Task.IsCompleted || clock.HasActiveTimerAt(due), timeout);
        Ensure(!retried.Task.IsCompleted && Volatile.Read(ref attempts) == 1,
            "the earlier topology pulse cannot reset the second contract's new backoff");
        clock.Advance(delay);
        Ensure(await retried.Task.WaitAsync(timeout) == due, "retry starts when the captured cohort's delay expires");
        await WaitUntilAsync(() => implementation.ContractPrepareWaitersForDiagnostics == 0 &&
            second.OpenBindings == 2 && third.OpenBindings == 2, timeout);
    }

    [Test]
    [NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AutoPrepareShouldRecheckAJoinedRejectionAfterSnapshotChange(bool manifestOnly)
    {
        var clock = new ManualTimeProvider();
        await using var first = await TcpServerScope.StartAsync("first", clock);
        await using var second = await TcpServerScope.StartAsync("second", clock);
        var one = Endpoint("first", first.Port, "blue");
        var two = Endpoint("second", second.Port, "green");
        var resolver = new ControllableResolver(new SharpLinkEndpointSnapshot(1, [one]));
        await using var client = SharpLinkClientBuilder.Create().DisableRequestTimeout().UseTimeProvider(clock)
            .UseReconnectPolicy(RefillPolicy)
            .DisableImplicitContractBinding()
            .UseEndpointResolver(resolver, SharpLinkTransportFactories.Sockets())
            .UseEndpointSelector(new IdSelector("second"))
            .Build();
        var implementation = (SharpLinkClient)client;
        var timeout = TimeSpan.FromSeconds(4);
        var options = new RpcProxyOptions { BalancePreparedEndpoints = true, AutoPrepareNewConnections = true };
        var proxy = client.CreateProxy<IConnectionBehaviorService>(options);
        await client.ConnectAsync();
        await proxy.PrepareAsync(timeout);

        // Put the worker into backoff so the explicit caller owns the next operation.
        var automatic = implementation.GetAutomaticSiteForTesting<IConnectionBehaviorService>()!;
        automatic.BeforePublishingPreparationForTests = (_, _) =>
            throw new SharpLinkException(SharpLinkErrorCode.ResourceExhausted, "busy");
        await PublishAdditionAsync(resolver, clock, new(2, [one, two]));
        var delay = TimeSpan.FromMilliseconds(250);
        var due = clock.GetTimestamp() + delay.Ticks;
        await WaitUntilAsync(() => clock.HasActiveTimerAt(due) && second.OpenBindings == 0, timeout);
        var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        automatic.BeforePublishingPreparationForTests = (_, _) =>
        {
            recovered.TrySetResult();
            return ValueTask.CompletedTask;
        };

        var channel = client.CreateContractChannel(client.GetLocalContract<IConnectionBehaviorService>(), options);
        var staged = new TaskCompletionSource<ContractBindAck>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reject = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ((SharpLinkClient.PreparedContractSite)channel).BeforePublishingPreparationForTests = async (ack, token) =>
        {
            staged.TrySetResult(ack);
            await reject.Task.WaitAsync(token);
            throw new SharpLinkException(SharpLinkErrorCode.FailedPrecondition, "previous snapshot rejected");
        };
        var pending = channel.PrepareAsync(timeout).AsTask();
        var binding = await staged.Task.WaitAsync(timeout);
        if (manifestOnly)
        {
            Ensure(implementation.GetVersionConnections().Single(c => c.EndpointId == "second")
                .TryGetConnection(out var peer), "the second Session is current");
            PublishManifest(implementation, peer.Session,
                new(long.MaxValue, [KeyValuePair.Create(binding.Contract, binding.Hash)]));
            clock.Advance(delay);
        }
        else
        {
            clock.Advance(TimeSpan.FromMilliseconds(1));
            await resolver.PublishAndWaitAsync(new(3, [two]));
        }

        // A distinct timer due at the worker's deadline proves that it has joined,
        // beyond the point where it merely reserved a waiter slot.
        var joinedDue = clock.GetTimestamp() + RpcSession.ContractBindingTimeout.Ticks;
        await WaitUntilAsync(() => implementation.ContractPrepareWaitersForDiagnostics == 2 &&
            clock.HasActiveTimerAt(joinedDue), timeout);
        reject.TrySetResult();
        Ensure((await CaptureSharpLinkException(pending).WaitAsync(timeout)).Code == SharpLinkErrorCode.FailedPrecondition,
            "the explicit caller receives the original rejection");
        await recovered.Task.WaitAsync(timeout);
        await WaitUntilAsync(() => implementation.ContractPrepareWaitersForDiagnostics == 0 &&
            second.OpenBindings == 1, timeout);
        Ensure(await proxy.Service.GetEndpointIdAsync() == "second",
            "the current snapshot recovers without another topology or manifest change");
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "PublishRemoteContractManifest")]
    private static extern void PublishManifest(SharpLinkClient client, RpcSession session, ProtocolV2ContractManifest manifest);

    private sealed class PreparationWaitClock(ManualTimeProvider clock) : TimeProvider
    {
        private int _delayedThread;

        internal void DelayNextTimerOnThisThread()
            => Volatile.Write(ref _delayedThread, Environment.CurrentManagedThreadId);

        public override long TimestampFrequency => clock.TimestampFrequency;
        public override long GetTimestamp() => clock.GetTimestamp();
        public override DateTimeOffset GetUtcNow() => clock.GetUtcNow();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            // Only the joining waiter is charged. Neither the original bind
            // nor a timer on a background thread can consume this advance.
            var current = Environment.CurrentManagedThreadId;
            if (Interlocked.CompareExchange(ref _delayedThread, 0, current) == current)
                clock.Advance(TimeSpan.FromMilliseconds(100));
            return clock.CreateTimer(callback, state, dueTime, period);
        }
    }

    [Test]
    [NotInParallel]
    public async Task AutoPrepareShouldLetExplicitWaitersFinishALargerCohort()
    {
        var clock = new ManualTimeProvider();
        await using var first = await TcpServerScope.StartAsync("first", clock);
        await using var second = await TcpServerScope.StartAsync("second", clock);
        await using var third = await TcpServerScope.StartAsync("third", clock);
        var one = Endpoint("first", first.Port, "blue");
        var two = Endpoint("second", second.Port, "green");
        var three = Endpoint("third", third.Port, "green");
        var resolver = new ControllableResolver(new SharpLinkEndpointSnapshot(1, [one]));
        var clientClock = new PreparationWaitClock(clock);
        await using var client = SharpLinkClientBuilder.Create().DisableRequestTimeout().UseTimeProvider(clientClock)
            .UseReconnectPolicy(RefillPolicy)
            .DisableImplicitContractBinding()
            .UseEndpointResolver(resolver, SharpLinkTransportFactories.Sockets())
            .UseCluster(options => options.MinReadyEndpoints = 3)
            .UseEndpointSelector(new IdSelector("third"))
            .Build();
        var timeout = TimeSpan.FromSeconds(4);
        var proxy = client.CreateProxy<IConnectionBehaviorService>(new RpcProxyOptions
        {
            BalancePreparedEndpoints = true,
            AutoPrepareNewConnections = true
        });
        await client.ConnectAsync();
        await proxy.PrepareAsync(timeout);
        var implementation = (SharpLinkClient)client;
        var site = implementation.GetAutomaticSiteForTesting<IConnectionBehaviorService>()!;
        var staged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var largerStaged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publishLarger = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var channel = client.CreateContractChannel(client.GetLocalContract<IConnectionBehaviorService>(),
            new RpcProxyOptions { BalancePreparedEndpoints = true });
        var manual = (SharpLinkClient.PreparedContractSite)channel;
        site.BeforePublishingPreparationForTests = manual.BeforePublishingPreparationForTests = (_, token) =>
        {
            if (staged.TrySetResult())
                return new(publish.Task.WaitAsync(token));
            largerStaged.TrySetResult();
            return new(publishLarger.Task.WaitAsync(token));
        };
        await PublishAdditionAsync(resolver, clock, new(2, [one, two]));
        await staged.Task.WaitAsync(timeout);
        await PublishAdditionAsync(resolver, clock, new(3, [one, two, three]));
        await client.WaitForReadinessAsync(3).AsTask().WaitAsync(timeout);
        var survivor = channel.PrepareAsync(timeout).AsTask();
        var shortBudget = TimeSpan.FromMilliseconds(200);
        var due = clock.GetTimestamp() + shortBudget.Ticks;
        clientClock.DelayNextTimerOnThisThread();
        var impatient = channel.PrepareAsync(shortBudget).AsTask();
        Ensure(clock.GetTimestamp() == due - TimeSpan.FromMilliseconds(100).Ticks &&
               clock.HasActiveTimerAt(due), "installing the waiter must not extend its original deadline");
        publish.TrySetResult();
        await largerStaged.Task.WaitAsync(timeout);
        clock.Advance(TimeSpan.FromMilliseconds(100));
        var failure = await CaptureSharpLinkException(impatient).WaitAsync(timeout);
        Ensure(failure.Code == SharpLinkErrorCode.DeadlineExceeded && !survivor.IsCompleted,
            "joining a second operation preserves the original deadline and the other waiter");
        publishLarger.TrySetResult();
        await survivor.WaitAsync(timeout);
        Ensure(first.OpenBindings == 1 && second.OpenBindings == 1 && third.OpenBindings == 1 &&
            await proxy.Service.GetEndpointIdAsync() == "third", "success includes every peer in the explicit snapshot");
    }

    [Test]
    [NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AutoPrepareShouldFollowASharedBalancedRoute(bool createAfterFirstCall)
    {
        var clock = new ManualTimeProvider();
        await using var first = await TcpServerScope.StartAsync("first", clock);
        await using var second = await TcpServerScope.StartAsync("second", clock);
        var one = Endpoint("first", first.Port, "blue");
        var resolver = new ControllableResolver(new SharpLinkEndpointSnapshot(1, [one]));
        await using var client = SharpLinkClientBuilder.Create().DisableRequestTimeout().UseTimeProvider(clock)
            .UseReconnectPolicy(RefillPolicy)
            .DisableImplicitContractBinding()
            .UseEndpointResolver(resolver, SharpLinkTransportFactories.Sockets())
            .UseEndpointSelector(new IdSelector("second"))
            .Build();
        var implementation = (SharpLinkClient)client;
        var timeout = TimeSpan.FromSeconds(4);
        var options = new RpcProxyOptions { BalancePreparedEndpoints = true, AutoPrepareNewConnections = true };
        var plain = client.CreateProxy<IConnectionBehaviorService>(new RpcProxyOptions { BalancePreparedEndpoints = true });
        var automatic = createAfterFirstCall ? null : client.CreateProxy<IConnectionBehaviorService>(options);
        await client.ConnectAsync();
        Ensure(implementation.GetAutomaticSiteForTesting<IConnectionBehaviorService>() is null,
            "creating a proxy and connecting do not prepare the contract");
        Ensure(await plain.Service.GetEndpointIdAsync().AsTask().WaitAsync(timeout) == "first",
            "the ordinary proxy publishes the shared route");
        if (createAfterFirstCall)
            Ensure(implementation.GetAutomaticSiteForTesting<IConnectionBehaviorService>() is null,
                "ordinary balancing does not opt in");
        automatic ??= client.CreateProxy<IConnectionBehaviorService>(options);
        Ensure(await automatic.Service.GetEndpointIdAsync().AsTask().WaitAsync(timeout) == "first" &&
            first.OpenBindings == 1, "the opted-in proxy reuses the first route");
        Ensure(implementation.GetAutomaticSiteForTesting<IConnectionBehaviorService>() is not null,
            "reusing a shared route must not skip automatic preparation");

        // No further call or explicit Prepare can supply the missing grant on B.
        await PublishAdditionAsync(resolver, clock, new(2, [one, Endpoint("second", second.Port, "green")]));
        await WaitUntilAsync(() => second.OpenBindings == 1 && implementation.ContractPrepareWaitersForDiagnostics == 0,
            timeout);
        Ensure(first.OpenBindings == 1 && await automatic.Service.GetEndpointIdAsync().AsTask().WaitAsync(timeout) == "second" &&
            await plain.Service.GetEndpointIdAsync().AsTask().WaitAsync(timeout) == "second",
            "both proxies share the expanded cohort while the first route remains healthy");
    }

    [Test]
    [NotInParallel]
    public async Task StrictChannelOptInShouldWaitForSharedBalancedPreparation()
    {
        await using var first = await TcpServerScope.StartAsync("first", TimeProvider.System);
        var resolver = new ControllableResolver(new SharpLinkEndpointSnapshot(1, [Endpoint("first", first.Port, "blue")]));
        await using var client = SharpLinkClientBuilder.Create().DisableRequestTimeout()
            .DisableImplicitContractBinding()
            .UseEndpointResolver(resolver, SharpLinkTransportFactories.Sockets())
            .Build();
        var implementation = (SharpLinkClient)client;
        var strict = client.CreateProxy<IConnectionBehaviorService>(new RpcProxyOptions
        {
            BalancePreparedEndpoints = true,
            RequireExplicitPreparation = true
        });
        _ = client.CreateContractChannel(client.GetLocalContract<IConnectionBehaviorService>(), new RpcProxyOptions
        {
            BalancePreparedEndpoints = true,
            RequireExplicitPreparation = true,
            AutoPrepareNewConnections = true
        });
        await client.ConnectAsync();
        var timeout = TimeSpan.FromSeconds(4);
        await client.CreateProxy<IConnectionBehaviorService>().PrepareAsync(timeout);
        await EnsureUnpreparedRouteAsync(strict.Service).WaitAsync(timeout);
        Ensure(implementation.GetAutomaticSiteForTesting<IConnectionBehaviorService>() is null,
            "a pin cannot activate automatic balancing or satisfy a strict balanced proxy");
        await strict.PrepareAsync(timeout);
        Ensure(implementation.GetAutomaticSiteForTesting<IConnectionBehaviorService>() is not null,
            "a successful balanced Prepare activates the registration's channel opt-in");
    }

    [Test]
    [NotInParallel]
    public async Task AutoPrepareShouldRequireAnExplicitBalancedPrepareAndDrainOnStop()
    {
        await using var first = await TcpServerScope.StartAsync("first");
        await using var replacement = await TcpServerScope.StartAsync("replacement");
        var resolver = new ControllableResolver(new SharpLinkEndpointSnapshot(1, [Endpoint("same", first.Port, "blue")]));
        await using var client = SharpLinkClientBuilder.Create().DisableRequestTimeout()
            .DisableImplicitContractBinding()
            .UseEndpointResolver(resolver, SharpLinkTransportFactories.Sockets())
            .Build();
        var implementation = (SharpLinkClient)client;
        var local = client.GetLocalContract<IConnectionBehaviorService>();
        var invalid = new RpcProxyOptions { AutoPrepareNewConnections = true };
        RequireBalanced(() => client.CreateProxy<IConnectionBehaviorService>(invalid));
        RequireBalanced(() => client.CreateContractChannel(local, invalid));

        var channel = client.CreateContractChannel(local, new RpcProxyOptions
        {
            BalancePreparedEndpoints = true,
            AutoPrepareNewConnections = true
        });
        var proxy = client.CreateProxy<IConnectionBehaviorService>(new RpcProxyOptions
        {
            BalancePreparedEndpoints = true,
            RequireExplicitPreparation = true
        });
        var timeout = TimeSpan.FromSeconds(4);
        await CaptureSharpLinkException(channel.PrepareAsync(timeout).AsTask());
        await client.ConnectAsync();
        await EnsureUnpreparedRouteAsync(proxy.Service);
        Ensure(implementation.GetAutomaticSiteForTesting<IConnectionBehaviorService>() is null && first.OpenBindings == 0,
            "neither a failed Prepare nor connectivity enrolls the contract");
        await channel.PrepareAsync(timeout);
        Ensure(await proxy.Service.GetEndpointIdAsync() == "first", "the generated and manual callers share a cohort");

        var staged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var site = implementation.GetAutomaticSiteForTesting<IConnectionBehaviorService>()!;
        site.BeforePublishingPreparationForTests = async (_, token) =>
        {
            staged.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            finally { canceled.TrySetResult(); }
        };
        await resolver.PublishAndWaitAsync(new SharpLinkEndpointSnapshot(2, [Endpoint("same", replacement.Port, "blue")]));
        await staged.Task.WaitAsync(timeout);
        await EnsureUnpreparedRouteAsync(proxy.Service);
        Ensure(replacement.OpenBindings == 1, "the reused endpoint ID requires a fresh physical binding");
        await client.StopAsync().AsTask().WaitAsync(timeout);
        Ensure(canceled.Task.IsCompletedSuccessfully && implementation.ContractPrepareWaitersForDiagnostics == 0,
            "Stop cancels the staged publication and drains the automatic waiter");
        await WaitUntilAsync(() => replacement.ActiveConnections == 0 && first.ActiveConnections == 0, timeout);

        static void RequireBalanced(Action create)
        {
            try { create(); }
            catch (ArgumentException error) when (error.ParamName == "options") { return; }
            throw new Exception("AutoPrepareNewConnections must reject a pinned proxy or channel.");
        }
    }
}
