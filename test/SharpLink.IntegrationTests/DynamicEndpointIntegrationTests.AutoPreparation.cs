using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class DynamicEndpointIntegrationTests
{
    private static readonly SharpLinkReconnectPolicy RefillPolicy =
        new(TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(1), 1, 1, 1, TimeSpan.Zero);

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
        await using var first = await TcpServerScope.StartAsync("first");
        await using var second = await TcpServerScope.StartAsync("second");
        var initial = Endpoint("first", first.Port, "blue");
        var resolver = new ControllableResolver(new SharpLinkEndpointSnapshot(1, [initial]));
        var clock = new ManualTimeProvider();
        await using var client = SharpClientBuilder.Create().DisableRequestTimeout().UseTimeProvider(clock)
            .UseReconnectPolicy(RefillPolicy)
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
        await using var first = await TcpServerScope.StartAsync("first");
        await using var second = await TcpServerScope.StartAsync("second");
        await using var third = await TcpServerScope.StartAsync("third");
        var one = Endpoint("first", first.Port, "blue");
        var two = Endpoint("second", second.Port, "green");
        var three = Endpoint("third", third.Port, "green");
        var resolver = new ControllableResolver(new SharpLinkEndpointSnapshot(1, [one]));
        var clock = new ManualTimeProvider();
        await using var client = SharpClientBuilder.Create().DisableRequestTimeout().UseTimeProvider(clock)
            .UseReconnectPolicy(RefillPolicy)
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
    public async Task AutoPrepareShouldLetExplicitWaitersFinishALargerCohort()
    {
        await using var first = await TcpServerScope.StartAsync("first");
        await using var second = await TcpServerScope.StartAsync("second");
        await using var third = await TcpServerScope.StartAsync("third");
        var one = Endpoint("first", first.Port, "blue");
        var two = Endpoint("second", second.Port, "green");
        var three = Endpoint("third", third.Port, "green");
        var resolver = new ControllableResolver(new SharpLinkEndpointSnapshot(1, [one]));
        var clock = new ManualTimeProvider();
        await using var client = SharpClientBuilder.Create().DisableRequestTimeout().UseTimeProvider(clock)
            .UseReconnectPolicy(RefillPolicy)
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
        var impatient = channel.PrepareAsync(TimeSpan.FromMilliseconds(200)).AsTask();
        clock.Advance(TimeSpan.FromMilliseconds(100));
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
    public async Task AutoPrepareShouldRequireAnExplicitBalancedPrepareAndDrainOnStop()
    {
        await using var first = await TcpServerScope.StartAsync("first");
        await using var replacement = await TcpServerScope.StartAsync("replacement");
        var resolver = new ControllableResolver(new SharpLinkEndpointSnapshot(1, [Endpoint("same", first.Port, "blue")]));
        await using var client = SharpClientBuilder.Create().DisableRequestTimeout()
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
        var proxy = client.CreateProxy<IConnectionBehaviorService>(new RpcProxyOptions { BalancePreparedEndpoints = true });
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
