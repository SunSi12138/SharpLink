using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;

[assembly: SharpLinkClusterContractAssembly(
    "runtime",
    typeof(SharpLink.IntegrationTests.IConnectionBehaviorService))]

namespace SharpLink.IntegrationTests;

public sealed class RuntimeMultiClusterIntegrationTests
{
    [Test]
    [NotInParallel]
    [Arguments("tcp")]
    [Arguments("shared-memory")]
    public async Task RuntimeSlotShouldKeepPublicProxyOnItsCapturedChild(string transport)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = budget.Token;
        var seq = 0;
        void Record(string edge, string? endpoint = null)
            => Console.WriteLine("NMULTI " + JsonSerializer.Serialize(new { seq = ++seq, transport, edge, endpoint }));
        bool sharedMemory = transport == "shared-memory";
        await using var first = await ServerScope.StartAsync("first", sharedMemory);
        await using var second = await ServerScope.StartAsync("second", sharedMemory);
        await using var client = SharpLinkMultiClusterClientBuilder.Create().DisableRequestTimeout()
            .AddCluster("bootstrap", first.ConfigureClient, slot => slot.AllowDynamicContracts = true)
            .Build();

        await client.StartAsync(ct);
        await client.WaitForReadyAsync("bootstrap", ct);
        var added = await client.AddClusterAsync("runtime", first.ConfigureClient, cancellationToken: ct);
        Ensure(added.Succeeded, $"the ordinary add publishes the first child: {added.Message}");
        await client.WaitForReadyAsync("runtime", ct);

        var old = client.CreateProxy<IConnectionBehaviorService>();
        var retained = client.CreateProxy<IConnectionBehaviorService>();
        await old.PrepareAsync(TimeSpan.FromSeconds(4), ct);
        var original = await old.Service.GetEndpointIdAsync();
        Ensure(original == "first",
            "the published runtime route must become usable after its explicit readiness wait");
        Record("OldPublicProxyPreparesAndCallsFirstChild", original);

        var replacement = await client.ReplaceClusterAsync("runtime", second.ConfigureClient, TimeSpan.FromSeconds(4), ct);
        Ensure(replacement is { Succeeded: true, Published: true, ReferencesReleased: true, ForcedStop: false },
            $"the normal whole-slot replacement publishes then drains the old child: {replacement.Message}");

        var fresh = client.CreateProxy<IConnectionBehaviorService>();
        await fresh.PrepareAsync(TimeSpan.FromSeconds(4), ct);
        var current = await fresh.Service.GetEndpointIdAsync();
        Ensure(current == "second",
            "a proxy created after replacement must bind to the new child");
        Record("NewPublicProxyPreparesAndCallsReplacementChild", current);
        var stalePrepare = await CaptureExceptionAsync(retained.PrepareAsync(TimeSpan.FromSeconds(4), ct).AsTask());
        var staleCall = await CaptureExceptionAsync(old.Service.GetEndpointIdAsync().AsTask());
        Ensure(stalePrepare is SharpLinkException { Code: SharpLinkErrorCode.ConnectionClosed } &&
               staleCall is SharpLinkException { Code: SharpLinkErrorCode.ConnectionClosed } &&
               await fresh.Service.GetEndpointIdAsync() == "second" &&
               (await client.CheckHealthAsync("bootstrap", ct)).Status == SharpLinkHealthStatus.Ready,
            "old handles never use the replacement, even when their first explicit Prepare comes after the swap");
        Record("SavedHandlesCannotBorrowReplacementAndBootstrapStaysReady");

        var removal = await client.RemoveClusterAsync("runtime", TimeSpan.FromSeconds(4), ct);
        Ensure(removal is { Succeeded: true, ReferencesReleased: true, ForcedStop: false },
            "a completed child stop must be reported as a graceful removal");
        var missingRoute = CaptureException(() => client.CreateProxy<IConnectionBehaviorService>());
        Ensure(missingRoute is InvalidOperationException &&
               (await client.CheckHealthAsync("bootstrap", ct)).Status == SharpLinkHealthStatus.Ready,
            "new proxy creation must fail immediately after the slot is removed");
        Record("NormalRemovalUnpublishesOnlyTheSelectedChild");
    }

    [Test]
    [NotInParallel]
    public async Task RuntimeDynamicResolverRequiresExactPreparationAndPreservesEndpointAdmission()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = budget.Token;
        var seq = 0;
        void Record(string edge, string? endpoint = null)
            => Console.WriteLine("NMULTI " + JsonSerializer.Serialize(new { seq = ++seq, transport = "tcp", edge, endpoint }));
        await using var first = await ServerScope.StartAsync("resolver-first");
        await using var second = await ServerScope.StartAsync("resolver-second");
        var resolver = new ControllableResolver(new SharpLinkEndpointSnapshot(
            1,
            [Endpoint("resolver-first", first.Port), Endpoint("resolver-second", second.Port)]));
        var selector = new ObserveEndpointSelection("resolver-first");
        var admission = new ObservePreparedEndpointAdmission();
        await using var client = SharpLinkMultiClusterClientBuilder.Create().DisableRequestTimeout()
            .AddCluster(
                "bootstrap",
                child => first.ConfigureClient(child.DisableImplicitContractBinding()),
                slot => slot.AllowDynamicContracts = true)
            .Build();
        await client.StartAsync(ct);
        await client.WaitForReadyAsync("bootstrap", ct);

        var added = await client.AddClusterAsync(
            "runtime",
            child => child
                .DisableImplicitContractBinding()
                .UseEndpointResolver(resolver, SharpLinkTransportFactories.Sockets())
                .UseEndpointSelector(selector)
                .UseEndpointAdmission(admission)
                .UseCluster(options =>
                {
                    options.MinReadyEndpoints = 2;
                    options.MaxConnections = 2;
                    options.MaxConnectionsPerEndpoint = 1;
                }), cancellationToken: ct);
        Ensure(added.Succeeded, $"the resolver-backed slot starts normally: {added.Message}");
        await client.WaitForReadyAsync("runtime", ct);
        await WaitUntilAsync(() => first.ActiveConnections == 2 && second.ActiveConnections == 1, ct);

        // Slot readiness means at least one usable client connection. The server's
        // accepted connection counts can precede the child's selection publication.
        // This fixture requires both endpoints in the selector's actual snapshot.
        var runtimeSlot = (SharpLinkClusterSlot)typeof(SharpLinkMultiClusterClient)
            .GetMethod("GetSlot", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(client, [new SharpLinkClusterKey("runtime")])!;
        var runtimeChild = runtimeSlot.Client;
        var bothReady = await runtimeChild.WaitForReadinessAsync(2, ct);
        Ensure(bothReady is { ActiveEndpoints: 2, ReadyEndpoints: 2, ReadyConnections: 2 },
            $"both resolver endpoints must be published before Prepare: {bothReady}");
        var proxy = client.CreateProxy<IConnectionBehaviorService>(new RpcProxyOptions { RequireExplicitPreparation = true });
        Ensure(selector.Calls == 0 && admission.Attempts.IsEmpty && first.OpenBindings == 0 && second.OpenBindings == 0,
            "factory and Ready require neither endpoint selection nor Bind nor call admission");
        Record("ResolverStartsTwoLiveUnpreparedEndpoints");

        await proxy.PrepareAsync(TimeSpan.FromSeconds(4), ct);
        var alreadyReady = proxy.PrepareAsync(TimeSpan.FromSeconds(4), ct);
        var completedSynchronously = alreadyReady.IsCompletedSuccessfully;
        var calls = selector.Calls;
        var options = selector.LastOptions;
        var attemptsBeforeCall = admission.Attempts.Count;
        var firstBindings = first.OpenBindings;
        var secondBindings = second.OpenBindings;
        var readiness = runtimeChild.GetReadinessSnapshot();
        Ensure(completedSynchronously && calls == 1 && options == 2 &&
               attemptsBeforeCall == 0 && firstBindings == 1 && secondBindings == 0,
            $"public Prepare uses one normal selector, no call policy and one actual binding on the chosen peer: " +
            $"sync={completedSynchronously}, calls={calls}, options={options}, admission={attemptsBeforeCall}, " +
            $"bindings={firstBindings}/{secondBindings}, readiness={readiness}");
        await alreadyReady;
        Record("ExplicitPrepareSelectsAndBindsOnlyFirst", "resolver-first");

        admission.PauseFirst = true;
        var denied = await CaptureExceptionAsync(proxy.Service.GetEndpointIdAsync().AsTask());
        Ensure(denied is SharpLinkException { Code: SharpLinkErrorCode.Unavailable } &&
               admission.Attempts.Count == 1 && admission.Attempts.Single().Id == "resolver-first" &&
               admission.Reports.IsEmpty && selector.Calls == 1 && second.OpenBindings == 0,
            "ordinary endpoint admission rejection does not try another Ready endpoint");
        admission.PauseFirst = false;
        Ensure(await proxy.Service.GetEndpointIdAsync() == "resolver-first", "the admitted call uses the same prepared Session");
        await WaitUntilAsync(() => admission.Reports.Count == 1, ct);
        Record("AttemptPolicyGovernsOnlyPreparedEndpoint", "resolver-first");

        resolver.Publish(new SharpLinkEndpointSnapshot(
            2,
            [Endpoint("resolver-second", second.Port)]));
        await WaitUntilAsync(() => first.ActiveConnections == 1 &&
            runtimeChild.GetReadinessSnapshot() is { ActiveEndpoints: 1, ReadyEndpoints: 1, ReadyConnections: 1 }, ct);
        var removed = await CaptureExceptionAsync(proxy.Service.GetEndpointIdAsync().AsTask());
        Ensure(removed is SharpLinkException { Code: SharpLinkErrorCode.Unavailable } && selector.Calls == 1 &&
               admission.Attempts.Count == 2 && second.OpenBindings == 0,
            "a normally retired Session does not borrow a binding or apply its policy decision to another peer");
        Record("ResolverUpdateRetiresOldSessionWithoutReroutingCalls");

        await proxy.PrepareAsync(TimeSpan.FromSeconds(4), ct);
        Ensure(await proxy.Service.GetEndpointIdAsync() == "resolver-second", "the same public proxy explicitly prepares the replacement route");
        await WaitUntilAsync(() => admission.Reports.Count == 2, ct);
        var attempts = admission.Attempts.ToArray();
        var reports = admission.Reports.ToArray();
        Ensure(selector.Calls == 2 && selector.LastOptions == 1 && first.OpenBindings == 0 && second.OpenBindings == 1 &&
               attempts.Select(attempt => attempt.Id).SequenceEqual(["resolver-first", "resolver-first", "resolver-second"]) &&
               attempts[1].Generation != attempts[2].Generation &&
               reports.SequenceEqual([(attempts[1].Id, attempts[1].Generation, SharpLinkEndpointOutcomeKind.Success),
                                      (attempts[2].Id, attempts[2].Generation, SharpLinkEndpointOutcomeKind.Success)]),
            "success reports retain the actual prepared endpoint and topology generation");
        Record("ExplicitReprepareUsesSecondAndReportsItsOwnGeneration", "resolver-second");

        var removal = await client.RemoveClusterAsync("runtime", TimeSpan.FromSeconds(4), ct);
        Ensure(removal.ReferencesReleased && resolver.DisposeCount == 1 &&
               (await client.CheckHealthAsync("bootstrap", ct)).Status == SharpLinkHealthStatus.Ready,
            "removed dynamic-resolver slot must release its resolver exactly once");
        Record("NormalRemovalReleasesResolverAndLeavesBootstrapReady");
    }

    [Test]
    [NotInParallel]
    public async Task StaticEndpointPolicyUpdateDoesNotMoveThePreparedProxy()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = budget.Token;
        await using var first = await ServerScope.StartAsync("static-a");
        await using var second = await ServerScope.StartAsync("static-b");
        var initial = new ObserveEndpointSelection("static-a");
        var updated = new ObserveEndpointSelection("static-b");
        var admission = new ObservePreparedEndpointAdmission();
        await using var client = SharpLinkClientBuilder.Create().DisableImplicitContractBinding()
            .UseRequestTimeout(TimeSpan.FromSeconds(4))
            .UseEndpoints([Endpoint("static-a", first.Port), Endpoint("static-b", second.Port)], SharpLinkTransportFactories.Sockets())
            .UseEndpointSelector(initial).UseEndpointAdmission(admission)
            .UseCluster(options =>
            {
                options.MinReadyEndpoints = 2;
                options.MaxConnections = 2;
                options.MaxConnectionsPerEndpoint = 1;
            })
            .Build();
        var proxy = client.CreateProxy<IConnectionBehaviorService>();
        await client.ConnectAsync(ct);
        await client.WaitForReadinessAsync(2, ct);
        await proxy.PrepareAsync(TimeSpan.FromSeconds(4), ct);
        Ensure(initial.Calls == 1 && initial.LastOptions == 2 && first.OpenBindings == 1 && second.OpenBindings == 0 &&
               admission.Attempts.IsEmpty, "the static cluster uses its selector only for the initial Prepare");

        client.UpdateEndpointSelector(updated).RequirePublished();
        await proxy.PrepareAsync(TimeSpan.FromSeconds(4), ct);
        Ensure(await proxy.Service.GetEndpointIdAsync() == "static-a", "a policy change does not migrate an already prepared proxy");
        await WaitUntilAsync(() => admission.Reports.Count == 1, ct);
        Ensure(initial.Calls == 1 && updated.Calls == 0 && first.OpenBindings == 1 && second.OpenBindings == 0 &&
               admission.Attempts.Single().Id == "static-a" && admission.Reports.Single().Id == "static-a",
            "the policy and terminal report observe only the originally prepared static endpoint");
    }

    [Test]
    [NotInParallel]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task PreparedFixedPoolSharesWorkWithoutMovingThePinnedHandle(bool useSharedMemory, bool expandOnDemand)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = budget.Token;
        var observer = new ObserveFixedPoolCalls();
        await using var server = await ServerScope.StartAsync("fixed-pool", useSharedMemory, interceptor: observer);
        var builder = SharpLinkClientBuilder.Create().DisableImplicitContractBinding()
            .UseRequestTimeout(TimeSpan.FromSeconds(4)).UseConnectionPool(pool =>
        {
            pool.MinConnections = expandOnDemand ? 1 : 2;
            pool.MaxConnections = 2;
        });
        server.ConfigureClient(builder);
        await using var client = builder.Build();
        await client.ConnectAsync(ct);
        var expectedInitialSessions = expandOnDemand ? 1 : 2;
        await WaitUntilAsync(() => server.ActiveConnections == expectedInitialSessions, ct);
        Ensure(server.OpenBindings == 0,
            "the initial physical connection handshakes do not prepare the contract");

        var pinned = client.CreateProxy<IConnectionBehaviorService>();
        var balanced = client.CreateProxy<IConnectionBehaviorService>(new RpcProxyOptions { BalancePreparedEndpoints = true });
        await pinned.PrepareAsync(TimeSpan.FromSeconds(4), ct);
        Ensure(await pinned.Service.PingAsync(3) == 4 && server.OpenBindings == 1,
            "pinned Prepare opens only one binding in a multi-connection pool");
        var pinnedSession = observer.UnarySessions.Single();

        await balanced.PrepareAsync(TimeSpan.FromSeconds(4), ct);
        Ensure(server.OpenBindings == expectedInitialSessions, "initial Prepare takes only currently Ready Sessions");
        var stream = ReadStreamAsync();
        try
        {
            Ensure(await observer.StreamStarted.Task.WaitAsync(ct) == pinnedSession,
                "the pinned handle keeps using its original Session after the cohort is prepared");
            if (expandOnDemand)
            {
                Ensure(await balanced.Service.PingAsync(7) == 8 && observer.UnarySessions.Last() == pinnedSession,
                    "the first overlap requests transport expansion but uses the prepared Session");
                await WaitUntilAsync(() => client.GetReadinessSnapshot().ReadyConnections == 2 &&
                    server.ActiveConnections == 2, ct);
                Ensure(await balanced.Service.PingAsync(8) == 9 &&
                       observer.UnarySessions.Last() == pinnedSession && server.OpenBindings == 1,
                    "a new Ready Session carries no business traffic until explicit Prepare");
                await balanced.PrepareAsync(TimeSpan.FromSeconds(4), ct);
                Ensure(server.OpenBindings == 2, "explicit Prepare extends the cohort to the second Session");
            }

            Ensure(await balanced.Service.PingAsync(9) == 10 &&
                   observer.UnarySessions.Count == (expandOnDemand ? 4 : 2) &&
                   observer.UnarySessions.Last() != pinnedSession,
                "ordinary work can use the other prepared Session while the pinned Session is busy");
        }
        finally
        {
            observer.ReleaseStream.TrySetResult();
            await stream.WaitAsync(ct);
        }

        Ensure(stream.Result.SequenceEqual([0, 1]) && await pinned.Service.PingAsync(4) == 5 &&
               observer.UnarySessions.Last() == pinnedSession && server.OpenBindings == 2,
            "both Sessions stay usable, with no implicit Bind or pinned route change");

        async Task<List<int>> ReadStreamAsync()
        {
            var values = new List<int>();
            await foreach (var item in pinned.Service.SlowRangeAsync(2, 1, ct).WithCancellation(ct))
                values.Add(item);
            return values;
        }
    }

    [Test]
    [NotInParallel]
    public async Task PreparedEndpointBalancingUsesOnlyExplicitlyBoundSessions()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(24));
        var ct = budget.Token;
        var seq = 0;
        void Record(string edge, string? endpoint = null)
            => Console.WriteLine("NMULTI " + JsonSerializer.Serialize(new { seq = ++seq, transport = "tcp", edge, endpoint }));
        await using var first = await ServerScope.StartAsync("resolver-first");
        await using var second = await ServerScope.StartAsync("resolver-second");
        var a = Endpoint("resolver-first", first.Port);
        var b = Endpoint("resolver-second", second.Port);
        var resolver = new ControllableResolver(new SharpLinkEndpointSnapshot(1, [a]));
        var admission = new ObservePreparedEndpointAdmission();
        await using var client = SharpLinkClientBuilder.Create().DisableImplicitContractBinding()
            .UseRequestTimeout(TimeSpan.FromSeconds(4))
            .UseEndpointResolver(resolver, SharpLinkTransportFactories.Sockets())
            .UseEndpointAdmission(admission)
            .UseLoadBalancing(SharpLinkLoadBalancingStrategy.RoundRobin)
            .UseCluster(options =>
            {
                // Dial every published endpoint in this two-endpoint fixture. The
                // resolver clamps the target to one while its initial snapshot has only A.
                options.MinReadyEndpoints = 2;
                options.MaxConnections = 2;
                options.MaxConnectionsPerEndpoint = 1;
            })
            .Build();
        var proxy = client.CreateProxy<IConnectionBehaviorService>(new RpcProxyOptions { BalancePreparedEndpoints = true });
        var pinned = client.CreateProxy<IConnectionBehaviorService>();
        await client.ConnectAsync(ct);
        await proxy.PrepareAsync(TimeSpan.FromSeconds(4), ct);
        await pinned.PrepareAsync(TimeSpan.FromSeconds(4), ct);
        Ensure(first.OpenBindings == 1 && admission.Attempts.IsEmpty &&
               await proxy.Service.GetEndpointIdAsync() == "resolver-first", "the initial cohort has one real prepared Session");
        Record("InitialCohortOpensOneActualRoute", "resolver-first");

        resolver.Publish(new SharpLinkEndpointSnapshot(2, [a, b]));
        await client.WaitForReadinessAsync(2, ct);
        var previousAttempts = admission.Attempts.Count;
        admission.PauseFirst = true;
        var denied = await CaptureExceptionAsync(proxy.Service.GetEndpointIdAsync().AsTask());
        admission.PauseFirst = false;
        Ensure(denied is SharpLinkException { Code: SharpLinkErrorCode.Unavailable } && second.OpenBindings == 0 &&
               admission.Attempts.Skip(previousAttempts).Select(attempt => attempt.Id).SequenceEqual(["resolver-first"]) &&
               await proxy.Service.GetEndpointIdAsync() == "resolver-first",
            "a newly Ready endpoint cannot receive admission attempts or RPCs before explicit preparation");
        Record("NewReadyEndpointIsExcludedWithoutPrepare", "resolver-first");

        previousAttempts = admission.Attempts.Count;
        await proxy.PrepareAsync(TimeSpan.FromSeconds(4), ct);
        Ensure(admission.Attempts.Count == previousAttempts && first.OpenBindings == 1 && second.OpenBindings == 1 &&
               await pinned.Service.GetEndpointIdAsync() == "resolver-first",
            "cohort extension preserves the pinned route and binds the new physical Session independently");
        var ordered = new string[6];
        for (var i = 0; i < ordered.Length; i++)
            ordered[i] = await proxy.Service.GetEndpointIdAsync();
        Ensure(ordered.Distinct().Order().SequenceEqual(["resolver-first", "resolver-second"]) &&
               ordered.Zip(ordered.Skip(1)).All(pair => pair.First != pair.Second),
            "framework round robin alternates between independently prepared Sessions");
        Record("ExplicitExtensionEnablesRoundRobinAcrossPreparedRoutes");

        resolver.Publish(new SharpLinkEndpointSnapshot(3, [b]));
        await WaitUntilAsync(() => first.ActiveConnections == 0, ct);
        Ensure(second.OpenBindings == 1 && await proxy.Service.GetEndpointIdAsync() == "resolver-second",
            "after normal removal the survivor was already prepared, so no cold call is required");
        Record("RemovedEndpointLeavesAlreadyPreparedSurvivor", "resolver-second");
    }

    [Test]
    [NotInParallel]
    public async Task PreparingCohortWaitsForAllRequestedDeployments()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = budget.Token;
        await using var first = await ServerScope.StartAsync("resolver-first");
        await using var pendingDeployment = await ServerScope.StartAsync("pending", exposeProbe: false);
        var a = Endpoint("resolver-first", first.Port);
        var b = Endpoint("resolver-second", pendingDeployment.Port);
        var resolver = new ControllableResolver(new SharpLinkEndpointSnapshot(1, [a]));
        await using var client = SharpLinkClientBuilder.Create().DisableImplicitContractBinding()
            .UseRequestTimeout(TimeSpan.FromSeconds(4))
            .UseEndpointResolver(resolver, SharpLinkTransportFactories.Sockets())
            .UseCluster(options =>
            {
                options.MinReadyEndpoints = 2;
                options.MaxConnections = 2;
                options.MaxConnectionsPerEndpoint = 1;
            })
            .Build();
        var cohort = client.CreateProxy<IConnectionBehaviorService>(new RpcProxyOptions
        {
            BalancePreparedEndpoints = true,
            RequireExplicitPreparation = true
        });
        await client.ConnectAsync(ct);
        Ensure(client.GetVersionConnections().Single().TryGetConnection(out var original),
            "the original endpoint owns a ready session");
        var sessionA = original.Session;
        var initialOperations = sessionA.ContractBindOperationForDiagnostics;
        resolver.Publish(new SharpLinkEndpointSnapshot(2, [a, b]));
        await client.WaitForReadinessAsync(2, ct);

        var result = await CaptureExceptionAsync(cohort.PrepareAsync(TimeSpan.FromSeconds(4), ct).AsTask());
        Ensure(result is SharpLinkException { Code: SharpLinkErrorCode.FailedPrecondition } &&
               sessionA.ContractBindOperationForDiagnostics == initialOperations + 1,
            "A actually bound before B reported the ordinary missing deployment");
        await WaitUntilAsync(() => first.OpenBindings == 0, ct);
        async Task CallUnpreparedAsync() => _ = await cohort.Service.GetEndpointIdAsync();
        var prematureCall = await CaptureExceptionAsync(CallUnpreparedAsync());
        Ensure(prematureCall is SharpLinkException { Code: SharpLinkErrorCode.Unavailable } &&
               pendingDeployment.OpenBindings == 0, "the unsuccessful cohort did not expose or leak A's provisional binding");

        resolver.Publish(new SharpLinkEndpointSnapshot(3, [a]));
        await WaitUntilAsync(() => pendingDeployment.ActiveConnections == 0, ct);
        await cohort.PrepareAsync(TimeSpan.FromSeconds(4), ct);
        Ensure(await cohort.Service.GetEndpointIdAsync() == "resolver-first" && first.OpenBindings == 1,
            "a later successful Prepare uses the remaining deployment on the original A Session");
    }

    private static Exception? CaptureException(Action action)
    {
        try
        {
            action();
            return null;
        }
        catch (Exception exception)
        {
            return exception;
        }
    }

    private static async Task<Exception?> CaptureExceptionAsync(Task task)
    {
        try
        {
            await task;
            return null;
        }
        catch (Exception exception)
        {
            return exception;
        }
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new Exception(message);
    }

    private static SharpLinkEndpoint Endpoint(string id, int port)
        => new()
        {
            Id = id,
            Address = new SharpLinkTcpAddress(IPAddress.Loopback.ToString(), port)
        };

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken ct)
    {
        while (!condition())
            await Task.Delay(5, ct);
    }

    private sealed class ObserveEndpointSelection(string preferred) : ISharpLinkEndpointSelector
    {
        internal int Calls { get; private set; }
        internal int LastOptions { get; private set; }

        public int Select(in SharpLinkEndpointSelectionContext context)
        {
            Calls++;
            LastOptions = context.Count;
            var first = -1;
            for (var i = 0; i < context.Count; i++)
            {
                if ((context.ExcludedMask & (1UL << i)) != 0)
                    continue;
                if (context[i].Endpoint.Id == preferred)
                    return i;
                if (first < 0)
                    first = i;
            }
            return first;
        }
    }

    private sealed class ObserveFixedPoolCalls : ISharpLinkInterceptor
    {
        internal ConcurrentQueue<string> UnarySessions { get; } = new();
        internal TaskCompletionSource<string> StreamStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleaseStream { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
            TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
        {
            var session = context.Call.SessionId ?? throw new InvalidOperationException("Missing server session.");
            if (context.Method.Kind == RpcMethodKind.ServerStreaming)
            {
                StreamStarted.TrySetResult(session);
                await ReleaseStream.Task.WaitAsync(context.CancellationToken);
            }
            else
            {
                UnarySessions.Enqueue(session);
            }

            return await next.InvokeAsync(request);
        }
    }

    private sealed class ObservePreparedEndpointAdmission : ISharpLinkEndpointAdmissionPolicy
    {
        internal bool PauseFirst { get; set; }
        internal ConcurrentQueue<(string Id, long Generation)> Attempts { get; } = new();
        internal ConcurrentQueue<(string Id, long Generation, SharpLinkEndpointOutcomeKind Kind)> Reports { get; } = new();

        public SharpLinkEndpointAdmissionDecision TryAcquire(in SharpLinkEndpointCandidate endpoint, in RpcMethodDescriptor method)
        {
            Attempts.Enqueue((endpoint.Endpoint.Id, endpoint.Generation));
            return new(!PauseFirst || endpoint.Endpoint.Id != "resolver-first", endpoint.Generation, null);
        }

        public void Report(in SharpLinkEndpointOutcome outcome, long token)
            => Reports.Enqueue((outcome.Endpoint.Endpoint.Id, token, outcome.Kind));
    }

    private sealed class ControllableResolver(SharpLinkEndpointSnapshot initial) : ISharpLinkEndpointResolver
    {
        private readonly Channel<SharpLinkEndpointSnapshot> _snapshots =
            Channel.CreateUnbounded<SharpLinkEndpointSnapshot>();
        private int _disposeCount;

        internal int DisposeCount => Volatile.Read(ref _disposeCount);

        public ValueTask<SharpLinkEndpointSnapshot> ResolveAsync(CancellationToken cancellationToken)
            => ValueTask.FromResult(initial);

        public async IAsyncEnumerable<SharpLinkEndpointSnapshot> WatchAsync(
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await foreach (var snapshot in _snapshots.Reader.ReadAllAsync(cancellationToken))
                yield return snapshot;
        }

        internal void Publish(SharpLinkEndpointSnapshot snapshot)
            => _snapshots.Writer.TryWrite(snapshot);

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Increment(ref _disposeCount) == 1)
                _snapshots.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ServerScope : IAsyncDisposable
    {
        private readonly ISharpLinkServer _server;
        private readonly CancellationTokenSource _shutdown;
        private readonly Task _runTask;

        private ServerScope(
            int port,
            string? memoryName,
            ISharpLinkServer server,
            CancellationTokenSource shutdown,
            Task runTask)
        {
            Port = port;
            MemoryName = memoryName;
            _server = server;
            _shutdown = shutdown;
            _runTask = runTask;
        }

        internal int Port { get; }
        internal int ActiveConnections => ServerRegistryTestAccessor.ActiveConnectionCount((SharpLinkServer)_server);
        internal int OpenBindings => ServerRegistryTestAccessor.ActiveConnections((SharpLinkServer)_server).Values
            .Sum(connection => connection.PreparedBindings.Snapshot().Open);
        private string? MemoryName { get; }

        internal void ConfigureClient(SharpLinkClientBuilder client)
        {
            if (MemoryName is { } name)
                client.UseSharedMemory(name);
            else
                client.UseTcp(IPAddress.Loopback.ToString(), Port);
        }

        internal static Task<ServerScope> StartAsync(string endpointId, bool sharedMemory = false, bool exposeProbe = true,
            ISharpLinkInterceptor? interceptor = null)
        {
            var builder = SharpLinkServerBuilder.Create();
            if (interceptor is not null)
                builder.AddInterceptor(interceptor);
            if (exposeProbe)
                builder.ReplaceService<IConnectionBehaviorService>(new ConnectionBehaviorService { EndpointId = endpointId });
            else
                builder.UseGeneratedManifestSource(new FixedGeneratedManifestSource([]));
            var memoryName = sharedMemory ? $"sl999-slot-{Guid.NewGuid():N}" : null;
            if (memoryName is null)
                builder.UseTcp(0, IPAddress.Loopback);
            else
                builder.UseSharedMemory(memoryName);
            var port = memoryName is null ? ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port : 0;
            var server = builder.Build();
            var shutdown = new CancellationTokenSource();
            var runTask = server.RunUntilStoppedAsync(shutdown.Token).AsTask();
            return Task.FromResult(new ServerScope(port, memoryName, server, shutdown, runTask));
        }

        public async ValueTask DisposeAsync()
        {
            await _shutdown.CancelAsync();
            await _server.DisposeAsync();
            try
            {
                await _runTask.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
            {
            }
            finally
            {
                _shutdown.Dispose();
            }
        }
    }
}
