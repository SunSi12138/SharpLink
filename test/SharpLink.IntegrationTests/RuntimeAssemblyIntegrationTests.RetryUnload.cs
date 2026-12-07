using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Reflection;
using System.Runtime.ExceptionServices;

namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    private const string RetryUnloadEndpointId = "collectible-retry";

    private static async Task VerifyCollectibleRetryUnloadAsync(string mode)
    {
        var admission = mode == "named-admission" ? new RetryCollectibleAdmissionPolicy() : null;
        await using var harness = await DynamicHarness.CreateAsync(configureTcp: admission is null ? null :
            (builder, port) => builder.UseEndpoint(new SharpLinkEndpoint
            {
                Id = RetryUnloadEndpointId,
                Address = new SharpLinkTcpAddress(IPAddress.Loopback.ToString(), port)
            }, SharpLinkTransportFactories.Sockets()).UseEndpointAdmission(admission));
        var initialConnection = admission is null ? null : harness.Client.GetVersionConnections().Single();
        var tracked = await InvokeCollectibleRetryAndUnloadAsync(harness, mode, admission);
        for (var attempt = 0; attempt < 20 && tracked.AnyAlive; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            await Task.Delay(20);
        }

        // Do not dispose the client or server, clear any global pools, or issue a
        // subsequent RPC to force a cached continuation out before this assertion.
        Ensure(!tracked.AnyAlive,
            $"retry {mode} must release collectible RPC owners while the harness is live; alive: {tracked.AliveNames}");
        EnsureClientAndServerCountersAreZero(harness, $"retry {mode}");
        if (initialConnection is not null)
        {
            var current = harness.Client.GetVersionConnections().Single();
            Ensure(initialConnection.TryGetConnection(out var initial) && current.TryGetConnection(out var ready) &&
                   ReferenceEquals(initial, ready), "the exact TCP connection remains ready through collectible unload");
        }
        GC.KeepAlive(harness);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<TrackedWeakReferences> InvokeCollectibleRetryAndUnloadAsync(
        DynamicHarness harness, string mode, RetryCollectibleAdmissionPolicy? admission)
    {
        var client = (SharpLinkClient)harness.Client;
        client.UpdateRetryPolicy(new SharpLinkRetryOptions
        {
            MaxAttempts = 2,
            InitialBackoff = TimeSpan.Zero,
            MaxBackoff = TimeSpan.Zero,
            JitterRatio = 0
        });
        Ensure(client.GetRetryPolicySnapshot().Kind == SharpLinkRetryPolicyKind.BuiltIn,
            "R01 collectible fixture must enable built-in retry");
        if (admission is not null)
            client.UpdateTelemetryDetailPolicy(SharpLinkTelemetryDetailMode.Basic);
        using var plugin = PluginBundle.Load($"retry-unload-{mode}");
        await RegisterAllAsync(harness, plugin);
        var proxy = await PrepareGeneratedServiceAsync(harness.Client, plugin.ContractType);
        var payloadType = plugin.GetContractType("SharpLink.DynamicPlugin.DynamicPayload");
        var payload = Activator.CreateInstance(payloadType)!;
        Ensure(plugin.ContractAssembly.IsCollectible && payloadType.IsCollectible &&
               proxy.GetType().IsCollectible, "real generated collectible RPC fixture");
        payloadType.GetProperty("Value")!.SetValue(payload, 5);
        payloadType.GetProperty("Label")!.SetValue(payload, "retry");
        payloadType.GetProperty("Parent")!.SetValue(payload, payload);
        ((System.Collections.IList)payloadType.GetProperty("Values")!.GetValue(payload)!).Add(7);

        var observeMeter = mode is "meter-only" or "intercepted-meter";
        var observeActivity = mode == "activity";
        var useInterceptor = mode is "intercepted" or "intercepted-meter";
        var observed = 0;
        var activities = 0;
        using var meter = observeMeter ? new MeterListener() : null;
        if (meter is not null)
        {
            meter.InstrumentPublished = static (instrument, owner) =>
            {
                if (instrument.Meter.Name == "SharpLink" && instrument.Name is
                    "sharplink.calls.started" or "sharplink.calls.completed" or "sharplink.calls.active")
                    owner.EnableMeasurementEvents(instrument);
            };
            meter.SetMeasurementEventCallback<long>((instrument, value, tags, state) =>
            {
                if (instrument.Name == "sharplink.calls.completed")
                    Interlocked.Add(ref observed, checked((int)value));
            });
            meter.Start();
        }
        using var activity = observeActivity ? new ActivityListener
        {
            ShouldListenTo = static source => source.Name == "SharpLink.Client",
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            SampleUsingParentId = static (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.AllData,
            ActivityStarted = _ => Interlocked.Increment(ref activities)
        } : null;
        if (activity is not null)
            ActivitySource.AddActivityListener(activity);

        var interceptor = useInterceptor ? new RetryCollectibleClientInterceptor() : null;
        if (interceptor is not null)
            harness.Client.ReplaceInterceptors([interceptor]);

        var tracked = CapturePluginRuntimeObjects(harness.Client, plugin.ContractAssembly);
        tracked.Add("RetryGeneratedProxy", proxy);
        tracked.Add("RetryContractAssembly", plugin.ContractAssembly);
        tracked.Add("RetryServiceAssembly", plugin.ServiceAssembly);
        tracked.Add("RetryContractType", plugin.ContractType);
        tracked.Add("RetryPayloadType", payloadType);
        tracked.Add("RetryRequestPayload", payload);

        try
        {
            // The admission variant needs the collectible receipt specifically. The
            // other variants also exercise ordinary results and first-attempt success.
            foreach (var methodName in admission is null
                         ? new[] { "RetryPayloadValueAsync", "RetryPayloadEchoAsync" }
                         : new[] { "RetryPayloadEchoAsync" })
            {
                var method = plugin.ContractType.GetMethod(methodName)!;
                Ensure(method.IsDefined(typeof(IdempotentAttribute), inherit: false),
                    "generated fixture must be idempotent");
                var resultType = method.ReturnType.GetGenericArguments()[0];
                Ensure(resultType.IsCollectible == (methodName == "RetryPayloadEchoAsync"),
                    "both result-type collectibility branches must be covered");
                plugin.InvokeServiceStatic("SharpLink.DynamicPlugin.DynamicPluginService", "FailNextRetryPayload");
                if (admission is not null)
                {
                    await VerifyCollectibleWireReceiptAsync(harness, proxy, method, payload, tracked, admission);
                }
                else
                {
                    await InvokePendingCollectibleRetryAsync(harness, proxy, method, payload, tracked, failFirst: true);
                    await InvokePendingCollectibleRetryAsync(harness, proxy, method, payload, tracked, failFirst: false);
                }
            }
            if (observeMeter)
                Ensure(Volatile.Read(ref observed) >= 4, "Meter observer must actually complete");
            if (observeActivity)
                Ensure(Volatile.Read(ref activities) >= 4, "client Activity must actually be created");
            if (interceptor is not null)
                Ensure(interceptor.Calls == 4, "client middleware must run once per logical call");
        }
        finally
        {
            if (interceptor is not null)
                harness.Client.ReplaceInterceptors([]);
            harness.Server.ReplaceInterceptors([]);
        }

        EnsureUnregisterReleased(await harness.Server.UnregisterAssemblyAsync(
            plugin.ServiceAssembly, TimeSpan.FromSeconds(2)), "retry service");
        EnsureUnregisterReleased(await harness.Server.UnregisterAssemblyAsync(
            plugin.ContractAssembly, TimeSpan.FromSeconds(2)), "retry server contract");
        EnsureUnregisterReleased(await harness.Client.UnregisterAssemblyAsync(
            plugin.ContractAssembly, TimeSpan.FromSeconds(2)), "retry client contract");
        tracked.Add("RetryAssemblyLoadContext", plugin.Unload());
        return tracked;
    }

    private static async Task VerifyCollectibleWireReceiptAsync(
        DynamicHarness harness, object proxy, MethodInfo method, object payload,
        TrackedWeakReferences tracked, RetryCollectibleAdmissionPolicy admission)
    {
        var throws = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
        EventHandler<FirstChanceExceptionEventArgs> observe = (_, args) =>
        {
            if (args.Exception is SharpLinkException { Code: SharpLinkErrorCode.Unavailable } error &&
                error.Message == "R01 test-only first-attempt failure")
            {
                lock (throws) throws.Add(error);
            }
        };
        AppDomain.CurrentDomain.FirstChanceException += observe;
        try
        {
            await InvokePendingCollectibleRetryAsync(harness, proxy, method, payload, tracked, failFirst: true);
        }
        finally
        {
            AppDomain.CurrentDomain.FirstChanceException -= observe;
        }

        Ensure(admission.Acquires == 2 && admission.Reports.SequenceEqual([
            (RetryUnloadEndpointId, SharpLinkEndpointOutcomeKind.RemoteError, SharpLinkErrorCode.Unavailable, true, 1L),
            (RetryUnloadEndpointId, SharpLinkEndpointOutcomeKind.Success, (SharpLinkErrorCode?)null, true, 2L)
        ]), "the named endpoint reports the observed failure and the successful retry once each");
        // The server fixture threw once. An exception-based receive would throw a
        // distinct error with the same wire message on the client before retrying.
        int distinctErrors;
        lock (throws)
        {
            distinctErrors = throws.Count;
            throws.Clear();
        }
        Ensure(distinctErrors == 1,
            $"the collectible retry must consume its wire error as a receipt; distinct errors: {distinctErrors}");
    }

    private static async Task InvokePendingCollectibleRetryAsync(
        DynamicHarness harness, object proxy, MethodInfo method, object payload,
        TrackedWeakReferences tracked, bool failFirst)
    {
        var hold = new RetryCollectibleServerInterceptor(failFirst);
        harness.Server.ReplaceInterceptors([hold]);
        // Use the actual generated ValueTask<T>. Convert once to Task after proving
        // it is pending; Result below reads the completed Task, not the pooled source.
        var valueTask = method.Invoke(proxy, [payload, CancellationToken.None])!;
        var valueTaskType = valueTask.GetType();
        try
        {
            await hold.Pending.Registered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Ensure(!(bool)valueTaskType.GetProperty("IsCompleted")!.GetValue(valueTask)!,
                "generated retry RPC must genuinely suspend before response");
        }
        finally
        {
            // Retire the server generation while the second/only attempt is pending.
            try { harness.Server.ReplaceInterceptors([]); }
            finally { hold.Pending.Release.TrySetResult(); }
        }

        var task = (Task)valueTaskType.GetMethod("AsTask")!.Invoke(valueTask, null)!;
        await task.WaitAsync(TimeSpan.FromSeconds(5));
        var result = task.GetType().GetProperty("Result")!.GetValue(task)!;
        if (result is int number)
            Ensure(number == 17, "collectible request with ordinary result");
        else
        {
            var type = result.GetType();
            Ensure(type.IsCollectible &&
                   (int)type.GetProperty("Value")!.GetValue(result)! == 5 &&
                   ReferenceEquals(type.GetProperty("Parent")!.GetValue(result), result),
                "collectible response is the decoded circular payload");
            tracked.Add("RetryDecodedResponse", result);
        }
        // TCP response delivery can race server interceptor unwind; do not
        // confuse that race with a duplicate/lost source consumption.
        var drainDeadline = Stopwatch.StartNew();
        while ((hold.Pending.Consumptions == 0 ||
                ServerCallAdmissionDiagnostics.ActiveCallCount(harness.Server) != 0) &&
               drainDeadline.Elapsed < TimeSpan.FromSeconds(5))
            await Task.Delay(10);
        Ensure(hold.Attempts == (failFirst ? 2 : 1) && hold.Pending.Consumptions == 1 &&
               ServerCallAdmissionDiagnostics.ActiveCallCount(harness.Server) == 0,
            "exactly the expected physical attempts, one gated terminal consumption and server drain");
    }

    private sealed class RetryCollectibleServerInterceptor(bool failFirst) : ISharpLinkServerInterceptor
    {
        private int _attempts;
        internal int Attempts => Volatile.Read(ref _attempts);
        internal RegisteredServerInterceptorHold Pending { get; } = new();

        public ValueTask InvokeAsync(SharpLinkServerInvocationContext context, SharpLinkServerInvocationDelegate next)
        {
            if (Interlocked.Increment(ref _attempts) == 1 && failFirst)
                return next(context); // The generated service supplies the retryable error.
            return Pending.InvokeAsync(context, next);
        }
    }

    private sealed class RetryCollectibleClientInterceptor : ISharpLinkClientInterceptor
    {
        private int _calls;
        internal int Calls => Volatile.Read(ref _calls);

        public ValueTask<SharpLinkClientInvocationResult> InvokeAsync(
            SharpLinkClientInvocationContext context, SharpLinkClientInvocationDelegate next)
        {
            Interlocked.Increment(ref _calls);
            return next(context);
        }
    }

    private sealed class RetryCollectibleAdmissionPolicy : ISharpLinkEndpointAdmissionPolicy
    {
        private int _acquires;
        internal int Acquires => Volatile.Read(ref _acquires);
        internal ConcurrentQueue<(string Endpoint, SharpLinkEndpointOutcomeKind Kind, SharpLinkErrorCode? Code,
            bool Observed, long Token)> Reports
        { get; } = new();

        public SharpLinkEndpointAdmissionDecision TryAcquire(in SharpLinkEndpointCandidate endpoint, in RpcMethodDescriptor method)
            => new(true, Interlocked.Increment(ref _acquires), RetryAfter: null);

        public void Report(in SharpLinkEndpointOutcome outcome, long token)
            => Reports.Enqueue((outcome.Endpoint.Endpoint.Id, outcome.Kind, outcome.ErrorCode, outcome.ResponseObserved, token));
    }
}
