using System.Collections.Concurrent;
using System.Diagnostics.Metrics;

namespace SharpLink.IntegrationTests;

[NotInParallel]
public partial class TelemetryIntegrationTests
{
    [Test]
    public async Task EarlyClientStreamDisposalShouldNotReportSuccessfulCompletion()
    {
        var activities = new ConcurrentQueue<ActivitySnapshot>();
        using var activityListener = new ActivityListener
        {
            ShouldListenTo = static source => source.Name == "SharpLink.Client",
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) =>
                ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => activities.Enqueue(new ActivitySnapshot(
                activity.Source.Name,
                activity.Status,
                activity.TagObjects.ToDictionary(
                    static pair => pair.Key,
                    static pair => pair.Value?.ToString())))
        };
        ActivitySource.AddActivityListener(activityListener);
        var measurements = new ConcurrentQueue<(string Name, double Value, string? Status)>();
        using var meter = new MeterListener();
        meter.InstrumentPublished = static (instrument, owner) =>
        {
            if (ReferenceEquals(instrument.Meter, SharpLinkTelemetry.Meter) &&
                instrument.Name is "sharplink.calls.started" or "sharplink.calls.completed" or
                    "sharplink.calls.failed" or "sharplink.calls.active" or "sharplink.calls.duration" or
                    "sharplink.calls.abandoned")
                owner.EnableMeasurementEvents(instrument);
        };
        void Observe(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            string? side = null;
            string? status = null;
            foreach (var tag in tags)
            {
                if (tag.Key == "rpc.side")
                    side = tag.Value as string;
                else if (tag.Key == "rpc.sharplink.status")
                    status = tag.Value as string;
                else if (tag.Key == "rpc.sharplink.termination_reason")
                    status = tag.Value as string;
            }
            if (side == "client")
                measurements.Enqueue((instrument.Name, value, status));
        }
        meter.SetMeasurementEventCallback<long>((instrument, value, tags, _) => Observe(instrument, value, tags));
        meter.SetMeasurementEventCallback<double>((instrument, value, tags, _) => Observe(instrument, value, tags));
        meter.Start();

        await using var harness = await TelemetryHarness.CreateAsync();
        var service = await harness.Client.PrepareTestServiceAsync<IInterceptorTestService>();
        await using (var stream = service.FailStreamAsync().GetAsyncEnumerator())
        {
            Ensure(await stream.MoveNextAsync() && stream.Current == 1,
                "early-disposal telemetry stream item");
        }

        var streamingActivity = activities.SingleOrDefault(static activity =>
            activity.Source == "SharpLink.Client" &&
            activity.Tags.TryGetValue("rpc.sharplink.method_kind", out var kind) &&
            kind == nameof(RpcMethodKind.ServerStreaming));
        Ensure(streamingActivity.Status == ActivityStatusCode.Error,
            "consumer-abandoned Client stream activity must not report success");
        Ensure(streamingActivity.Tags.TryGetValue("error.type", out var errorType) &&
               errorType == typeof(OperationCanceledException).FullName,
            "consumer-abandoned Client stream activity should retain cancellation identity");
        Ensure(measurements.Count(x => x.Name == "sharplink.calls.started") == 1 &&
               measurements.Count(x => x.Name == "sharplink.calls.failed" && x.Status == "Cancelled") == 1 &&
               measurements.Count(x => x.Name == "sharplink.calls.duration" && x.Status == "Cancelled") == 1 &&
               measurements.Count(x => x.Name == "sharplink.calls.abandoned" && x.Status == "consumer_abandoned") == 1 &&
               measurements.All(x => x.Name != "sharplink.calls.completed") &&
               measurements.Where(x => x.Name == "sharplink.calls.active").Sum(x => x.Value) == 0,
            "consumer abandonment retains exact cancellation, duration, active and abandoned metrics");
        Ensure(((ISharpLinkClientDrainInspector)harness.Client).ActiveCallCount == 0,
            "early ServerStreaming disposal releases logical ownership");
    }

    [Test]
    public async Task PreparedRpcShouldReuseNumericMetricIdentityAcrossCalls()
    {
        var load = SharpLinkAssemblyManifestLoader.TryLoad(typeof(IInterceptorTestService).Assembly, out var manifest);
        Ensure(load.Succeeded, "generated telemetry contract manifest");
        var contract = manifest!.Contracts.Single(item => item.ContractType == typeof(IInterceptorTestService));
        var unary = contract.Methods.Single(item => item.Name == nameof(IInterceptorTestService.DescribeNumberAsync));
        // TUnit's HTML reporter subscribes to every source. It requests full data for
        // children of its test trace, so give this fixture an independent, unregistered trace.
        // Both the client call and the server's Task.Run inherit this context.
        using var samplingTrace = new Activity("SharpLink.SamplingContract")
            .SetIdFormat(ActivityIdFormat.W3C)
            .SetParentId(ActivityTraceId.CreateRandom(), ActivitySpanId.CreateRandom(), ActivityTraceFlags.None)
            .Start();
        await using var harness = await TelemetryHarness.CreateAsync();
        var service = await harness.Client.PrepareTestServiceAsync<IInterceptorTestService>();
        await VerifyPreparedIdentityAsync(service, contract.ContractId, unary.MethodId);
        await VerifySamplingModesAsync(service, contract.ContractId, unary.MethodId);
    }

    private static async Task VerifyPreparedIdentityAsync(IInterceptorTestService service, long expectedContractId, long expectedMethodId)
    {
        // ActivitySource delivers Stop to listeners registered at Stop, not at Start.
        // Finish the full-sample observations before swapping source listeners.
        var completedActivities = new ConcurrentQueue<ActivitySource>();
        var activitiesFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var activityListener = new ActivityListener
        {
            ShouldListenTo = static source => source.Name is "SharpLink.Client" or "SharpLink.Server",
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            SampleUsingParentId = static (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                if (activity.OperationName == "sharplink.rpc" &&
                    activity.GetTagItem("rpc.sharplink.contract_id") is long contractId && contractId == expectedContractId &&
                    activity.GetTagItem("rpc.sharplink.method_id") is long methodId && methodId == expectedMethodId)
                {
                    completedActivities.Enqueue(activity.Source);
                    if (completedActivities.Count >= 4)
                        activitiesFinished.TrySetResult();
                }
            }
        };
        ActivitySource.AddActivityListener(activityListener);
        var observations = new ConcurrentQueue<(string Side, object Contract, object Method, bool ActivityMatches)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = static (instrument, owner) =>
        {
            if (ReferenceEquals(instrument.Meter, SharpLinkTelemetry.Meter) &&
                instrument.Name == "sharplink.calls.started")
                owner.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            string? side = null;
            object? contractTag = null;
            object? methodTag = null;
            foreach (var tag in tags)
            {
                if (tag.Key == "rpc.side")
                    side = tag.Value as string;
                else if (tag.Key == "rpc.sharplink.contract_id")
                    contractTag = tag.Value;
                else if (tag.Key == "rpc.sharplink.method_id")
                    methodTag = tag.Value;
            }
            if (side is not null && contractTag is long contractId && contractId == expectedContractId &&
                methodTag is long methodId && methodId == expectedMethodId)
            {
                var activity = Activity.Current;
                observations.Enqueue((side, contractTag, methodTag,
                    ReferenceEquals(contractTag, activity?.GetTagItem("rpc.sharplink.contract_id")) &&
                    ReferenceEquals(methodTag, activity?.GetTagItem("rpc.sharplink.method_id"))));
            }
        });
        listener.Start();

        Ensure(await service.DescribeNumberAsync(4) == 5, "first unary result");
        Ensure(await service.DescribeNumberAsync(5) == 6, "second unary result");
        await activitiesFinished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var clientStops = completedActivities.Count(source => ReferenceEquals(source, SharpLinkTelemetry.ClientActivitySource));
        var serverStops = completedActivities.Count(source => ReferenceEquals(source, SharpLinkTelemetry.ServerActivitySource));
        Ensure(clientStops == 2 && serverStops == 2,
            $"original Activity terminals before switching listeners: client={clientStops}, server={serverStops}");
        foreach (var side in new[] { "client", "server" })
        {
            var calls = observations.Where(item => item.Side == side).ToArray();
            Ensure(calls.Length == 2, $"{side}: exactly two started measurements with numeric IDs");
            Ensure(ReferenceEquals(calls[0].Contract, calls[1].Contract) &&
                   ReferenceEquals(calls[0].Method, calls[1].Method),
                $"{side}: separate calls must reuse their registered numeric tag objects");
            Ensure(calls.All(item => item.ActivityMatches),
                $"{side}: the sampled RPC Activities must use that registration's numeric tags");
        }
    }

    private static async Task VerifySamplingModesAsync(IInterceptorTestService service, long contractId, long methodId)
    {
        const string contractTag = "rpc.sharplink.contract_id";
        const string methodTag = "rpc.sharplink.method_id";
        foreach (var mode in new[]
                 {
                     ActivitySamplingResult.None,
                     ActivitySamplingResult.PropagationData,
                     ActivitySamplingResult.AllDataAndRecorded
                 })
        {
            var declines = mode == ActivitySamplingResult.None;
            var full = mode == ActivitySamplingResult.AllDataAndRecorded;
            var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var sampled = new ConcurrentQueue<ActivitySource>();
            var competingSamples = new ConcurrentQueue<ActivitySource>();
            var started = new ConcurrentQueue<Activity>();
            var activities = new ConcurrentQueue<(ActivitySource Source, bool AllData, bool Recorded, object? Contract, object? Method)>();
            var durations = new ConcurrentQueue<(string? Side, string? Status, object? Contract, object? Method, double Value)>();

            void ObserveTerminal()
            {
                if (durations.Any(item => item.Side == "client") && durations.Any(item => item.Side == "server") &&
                    activities.Any(item => ReferenceEquals(item.Source, SharpLinkTelemetry.ClientActivitySource)) &&
                    activities.Any(item => ReferenceEquals(item.Source, SharpLinkTelemetry.ServerActivitySource)))
                    settled.TrySetResult();
            }

            ActivitySamplingResult Sample(ActivitySource source, string name)
            {
                if (name == "sharplink.rpc")
                    sampled.Enqueue(source);
                return mode;
            }

            using var activityListener = new ActivityListener
            {
                ShouldListenTo = static source => ReferenceEquals(source, SharpLinkTelemetry.ClientActivitySource) ||
                    ReferenceEquals(source, SharpLinkTelemetry.ServerActivitySource),
                Sample = (ref ActivityCreationOptions<ActivityContext> options) => Sample(options.Source, options.Name),
                SampleUsingParentId = (ref ActivityCreationOptions<string> options) => Sample(options.Source, options.Name),
                ActivityStarted = activity =>
                {
                    if (activity.OperationName == "sharplink.rpc")
                        started.Enqueue(activity);
                },
                ActivityStopped = activity =>
                {
                    if (started.Any(item => ReferenceEquals(item, activity)))
                    {
                        activities.Enqueue((activity.Source, activity.IsAllDataRequested, activity.Recorded,
                            activity.GetTagItem(contractTag), activity.GetTagItem(methodTag)));
                        ObserveTerminal();
                    }
                }
            };
            ActivitySource.AddActivityListener(activityListener);

            ActivitySamplingResult SampleCompeting(ActivitySource source, string name)
            {
                if (name == "sharplink.rpc")
                    competingSamples.Enqueue(source);
                return ActivitySamplingResult.PropagationData;
            }

            // None is this listener's decision, not a veto of another listener.
            using var competingListener = new ActivityListener
            {
                ShouldListenTo = activityListener.ShouldListenTo,
                Sample = (ref ActivityCreationOptions<ActivityContext> options) => SampleCompeting(options.Source, options.Name),
                SampleUsingParentId = (ref ActivityCreationOptions<string> options) => SampleCompeting(options.Source, options.Name)
            };
            if (declines)
                ActivitySource.AddActivityListener(competingListener);

            using var meterListener = new MeterListener();
            meterListener.InstrumentPublished = static (instrument, listener) =>
            {
                if (ReferenceEquals(instrument.Meter, SharpLinkTelemetry.Meter) &&
                    instrument.Name == "sharplink.calls.duration")
                    listener.EnableMeasurementEvents(instrument);
            };
            meterListener.SetMeasurementEventCallback<double>((_, value, tags, _) =>
            {
                string? side = null;
                string? status = null;
                object? contract = null;
                object? method = null;
                foreach (var tag in tags)
                {
                    switch (tag.Key)
                    {
                        case "rpc.side": side = tag.Value as string; break;
                        case "rpc.sharplink.status": status = tag.Value as string; break;
                        case contractTag: contract = tag.Value; break;
                        case methodTag: method = tag.Value; break;
                    }
                }
                if (contract is long observedContract && observedContract == contractId &&
                    method is long observedMethod && observedMethod == methodId)
                {
                    durations.Enqueue((side, status, contract, method, value));
                    ObserveTerminal();
                }
            });
            meterListener.Start();

            Ensure(await service.DescribeNumberAsync(6) == 7, $"{mode}: sampled unary result");
            try
            {
                await settled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (TimeoutException exception)
            {
                var clientDurations = durations.Count(item => item.Side == "client");
                var serverDurations = durations.Count(item => item.Side == "server");
                var clientStops = activities.Count(item => ReferenceEquals(item.Source, SharpLinkTelemetry.ClientActivitySource));
                var serverStops = activities.Count(item => ReferenceEquals(item.Source, SharpLinkTelemetry.ServerActivitySource));
                throw new InvalidOperationException(
                    $"{mode}: telemetry did not settle (client durations/stops={clientDurations}/{clientStops}, " +
                    $"server durations/stops={serverDurations}/{serverStops})", exception);
            }

            foreach (var (source, side) in new[]
                     {
                         (SharpLinkTelemetry.ClientActivitySource, "client"),
                         (SharpLinkTelemetry.ServerActivitySource, "server")
                     })
            {
                var samplerCalls = sampled.Count(item => ReferenceEquals(item, source));
                var activityStarts = started.Count(item => ReferenceEquals(item.Source, source));
                var activityStops = activities.Where(item => ReferenceEquals(item.Source, source)).ToArray();
                var sideDurations = durations.Where(item => item.Side == side).ToArray();
                Ensure(samplerCalls > 0, $"{mode}/{side}: the SharpLink source did not consult the sampler");
                if (declines)
                {
                    Ensure(competingSamples.Any(item => ReferenceEquals(item, source)),
                        $"{mode}/{side}: the independent listener must request propagation data");
                }
                Ensure(activityStarts == 1 && activityStops.Length == 1,
                    $"{mode}/{side}: starts={activityStarts}, stops={activityStops.Length}, expected=1; " +
                    $"sampler callbacks={samplerCalls}");
                Ensure(sideDurations.Length == 1,
                    $"{mode}/{side}: duration measurements={sideDurations.Length}, expected=1");
                var duration = sideDurations[0];
                Ensure(duration.Status == "Ok" && duration.Contract is long measuredContract && measuredContract == contractId &&
                       duration.Method is long measuredMethod && measuredMethod == methodId &&
                       double.IsFinite(duration.Value) && duration.Value >= 0,
                    $"{mode}/{side}: Meter records one successful business duration independently of sampling");
                var activity = activityStops[0];
                Ensure(activity.AllData == full && (!full || activity.Recorded),
                    $"{mode}/{side}: full data and recording must follow the full sampling decision");
                Ensure(full
                        ? activity.Contract is long emittedContract && emittedContract == contractId &&
                          activity.Method is long emittedMethod && emittedMethod == methodId
                        : activity.Contract is null && activity.Method is null,
                    $"{mode}/{side}: generated identity tags are present only for full data");
            }
            Ensure(durations.Count == 2, $"{mode}: unexpected side among {durations.Count} matching duration measurements");
        }
    }

    [Test]
    public async Task PendingServerMetricsShouldCompleteBeforeResponseAndIsolateCallbacks()
    {
        var ambient = new AsyncLocal<string?>();
        var mapper = new MetricsCompletionMapper(ambient);
        await using var harness = await InterceptorHarness.CreateAsync(exceptionMapper: mapper,
            serviceOverride: new InterceptorTestService { ReturnFaultedTask = true });
        var service = harness.Service;
        var started = 0;
        var completed = 0;
        var failed = 0;
        var active = 0L;
        var duration = 0;
        var sampled = 0;
        // TUnit or another process-wide diagnostic observer may subscribe to ActivitySource.
        // The standalone allocation-gate probe enforces the actual no-Activity branch.
        var traceListenersPresent = SharpLinkTelemetry.ServerActivitySource.HasListeners();
        using var listener = new MeterListener();
        listener.InstrumentPublished = static (instrument, owner) =>
        {
            if (ReferenceEquals(instrument.Meter, SharpLinkTelemetry.Meter) &&
                instrument.Name is "sharplink.calls.started" or "sharplink.calls.completed" or
                    "sharplink.calls.failed" or "sharplink.calls.active" or "sharplink.calls.duration")
                owner.EnableMeasurementEvents(instrument);
        };
        static bool IsServer(ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            foreach (var tag in tags)
                if (tag.Key == "rpc.side" && tag.Value is "server")
                    return true;
            return false;
        }
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            if (!IsServer(tags))
                return;
            switch (instrument.Name)
            {
                case "sharplink.calls.started":
                    if (Activity.Current?.Source.Name == "SharpLink.Server")
                        Interlocked.Increment(ref sampled);
                    Interlocked.Increment(ref started);
                    break;
                case "sharplink.calls.completed":
                    Interlocked.Increment(ref completed);
                    break;
                case "sharplink.calls.failed":
                    Interlocked.Increment(ref failed);
                    ambient.Value = "meter callback";
                    throw new InvalidOperationException("injected Meter callback failure");
                case "sharplink.calls.active":
                    Interlocked.Add(ref active, value);
                    break;
            }
        });
        listener.SetMeasurementEventCallback<double>((instrument, _, tags, _) =>
        {
            if (instrument.Name == "sharplink.calls.duration" && IsServer(tags))
                Interlocked.Increment(ref duration);
        });
        listener.Start();

        InterceptorTestService.ResetDelayedCall();
        var success = service.DelayedAsync().AsTask();
        try
        {
            await InterceptorTestService.DelayedCallStarted.WaitAsync(TimeSpan.FromSeconds(3));
            Ensure(!success.IsCompleted && Volatile.Read(ref active) == 1 && Volatile.Read(ref completed) == 0,
                "pending handler owns one active metric until its result");
        }
        finally
        {
            InterceptorTestService.ReleaseDelayedCall();
        }
        Ensure(await success.WaitAsync(TimeSpan.FromSeconds(3)) == 42, "pending result");
        Ensure(Volatile.Read(ref completed) == 1 && Volatile.Read(ref active) == 0 &&
               Volatile.Read(ref duration) == 1, "server completion metrics precede the response");

        InterceptorTestService.ResetDelayedCall();
        var failure = service.DelayedAsync().AsTask();
        try
        {
            await InterceptorTestService.DelayedCallStarted.WaitAsync(TimeSpan.FromSeconds(3));
            Ensure(!failure.IsCompleted && Volatile.Read(ref active) == 1 && Volatile.Read(ref failed) == 0,
                "pending fault has not yet completed metrics");
        }
        finally
        {
            InterceptorTestService.FailDelayedCall();
        }
        try
        {
            await failure.WaitAsync(TimeSpan.FromSeconds(3));
            throw new Exception("expected mapped pending service failure");
        }
        catch (SharpLinkException error)
        {
            Ensure(error.Code == SharpLinkErrorCode.FailedPrecondition, "original mapped service failure");
        }
        Ensure(mapper.Calls == 1 && !mapper.SawMeterContext,
            "completion callback must not leak its ExecutionContext into exception mapping");
        Ensure(Volatile.Read(ref failed) == 1 && Volatile.Read(ref duration) == 2 &&
               Volatile.Read(ref active) == 0, "failed metric observer cannot skip remaining accounting");

        Ensure(await service.DescribeNumberAsync(41) == 42, "connection remains usable");
        var counts = $"started={Volatile.Read(ref started)}, completed={Volatile.Read(ref completed)}, " +
            $"failed={Volatile.Read(ref failed)}, active={Volatile.Read(ref active)}, duration={Volatile.Read(ref duration)}, " +
            $"sampled={Volatile.Read(ref sampled)}, hostTraceListeners={traceListenersPresent}";
        Console.WriteLine($"[ServerMetricsOwner] {counts}");
        Ensure(Volatile.Read(ref started) == 3 && Volatile.Read(ref completed) == 2 &&
               Volatile.Read(ref failed) == 1 && Volatile.Read(ref active) == 0 &&
               Volatile.Read(ref duration) == 3,
            $"success, failure and inline completion are exactly once: {counts}");
        Ensure(traceListenersPresent || Volatile.Read(ref sampled) == 0,
            $"without a trace listener no server Activity may be created: {counts}");

        // With an active span, completion cannot use the meter-only handoff. A
        // synchronously faulted result must still isolate the Meter callback.
        using var traces = new ActivityListener
        {
            ShouldListenTo = static source => ReferenceEquals(source, SharpLinkTelemetry.ServerActivitySource),
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded
        };
        ActivitySource.AddActivityListener(traces);
        for (var i = 0; i < 2; i++)
        {
            try
            {
                var failureTask = i == 0 ? service.FailAsync() : service.FailMappedAsync();
                await failureTask.AsTask().WaitAsync(TimeSpan.FromSeconds(3));
                throw new Exception("expected mapped synchronous service failure");
            }
            catch (SharpLinkException error)
            {
                Ensure(error.Code == SharpLinkErrorCode.FailedPrecondition, "mapped synchronous service failure");
            }
            Ensure(mapper.Calls == 2 + i && !mapper.SawMeterContext && !mapper.SawServerActivity &&
                Volatile.Read(ref failed) == 2 + i && Volatile.Read(ref active) == 0 &&
                Volatile.Read(ref duration) == 4 + i,
                "faulted results and direct throws must restore the caller context and close one scope");
        }
    }

    private sealed class MetricsCompletionMapper(AsyncLocal<string?> ambient) : IRpcExceptionMapper
    {
        internal int Calls { get; private set; }
        internal bool SawMeterContext { get; private set; }
        internal bool SawServerActivity { get; private set; }

        public SharpLinkException Map(Exception exception, SharpLinkServerInvocationContext context)
        {
            Calls++;
            SawMeterContext = ambient.Value == "meter callback";
            SawServerActivity = ReferenceEquals(Activity.Current?.Source, SharpLinkTelemetry.ServerActivitySource);
            return new SharpLinkException(SharpLinkErrorCode.FailedPrecondition, "mapped pending failure", exception);
        }
    }

    [Test]
    public async Task RpcShouldPublishActivitiesAndRequiredMetrics()
    {
        await VerifyOneWayBusinessTerminalAsync();

        var activities = new ConcurrentQueue<ActivitySnapshot>();
        using var activityListener = new ActivityListener
        {
            ShouldListenTo = static source => source.Name is "SharpLink.Client" or "SharpLink.Server",
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) =>
                ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => activities.Enqueue(new ActivitySnapshot(
                activity.Source.Name,
                activity.Status,
                activity.TagObjects.ToDictionary(
                    static pair => pair.Key,
                    static pair => pair.Value?.ToString())))
        };
        ActivitySource.AddActivityListener(activityListener);

        var instrumentNames = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        var measurements = new ConcurrentQueue<MetricMeasurement>();
        using var meterListener = new MeterListener();
        meterListener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name != "SharpLink")
                return;
            instrumentNames.TryAdd(instrument.Name, 0);
            listener.EnableMeasurementEvents(instrument);
        };
        meterListener.SetMeasurementEventCallback<long>((instrument, measurement, _, _) =>
            measurements.Enqueue(new MetricMeasurement(instrument.Name, measurement)));
        meterListener.SetMeasurementEventCallback<double>((instrument, measurement, _, _) =>
            measurements.Enqueue(new MetricMeasurement(instrument.Name, measurement)));
        _ = SharpLinkTelemetry.Meter;
        meterListener.Start();

        await using (var harness = await TelemetryHarness.CreateAsync())
        {
            var service = await harness.Client.PrepareTestServiceAsync<IInterceptorTestService>();
            Ensure(activities.IsEmpty && !measurements.Any(static value => value.Name == "sharplink.calls.started"),
                "preparing the route must not emit business-call telemetry");
            Ensure(await service.DescribeNumberAsync(4) == 5, "telemetry unary result");

            var stream = service.FailStreamAsync().GetAsyncEnumerator();
            try
            {
                Ensure(await stream.MoveNextAsync() && stream.Current == 1, "telemetry stream item");
                await CaptureSharpLinkException(stream.MoveNextAsync().AsTask());
            }
            finally
            {
                await stream.DisposeAsync();
            }
        }

        var requiredInstruments = new[]
        {
            "sharplink.connections.active",
            "sharplink.connections.reconnects",
            "sharplink.calls.started",
            "sharplink.calls.completed",
            "sharplink.calls.failed",
            "sharplink.calls.active",
            "sharplink.calls.duration",
            "sharplink.transport.bytes.sent",
            "sharplink.transport.bytes.received",
            "sharplink.send.queue.bytes",
            "sharplink.requests.pending",
            "sharplink.streams.active",
            "sharplink.protocol.failures",
            "sharplink.authentication.failures",
            "sharplink.resource_exhausted",
            "sharplink.calls.abandoned",
            "sharplink.responses.late_dropped"
        };
        foreach (var name in requiredInstruments)
            Ensure(instrumentNames.ContainsKey(name), $"published metric {name}");

        var load = SharpLinkAssemblyManifestLoader.TryLoad(typeof(IInterceptorTestService).Assembly, out var manifest);
        Ensure(load.Succeeded, "generated telemetry contract manifest");
        var contract = manifest!.Contracts.Single(item => item.ContractType == typeof(IInterceptorTestService));
        var unary = contract.Methods.Single(item => item.Name == nameof(IInterceptorTestService.DescribeNumberAsync));
        var contractId = contract.ContractId.ToString();
        var methodId = unary.MethodId.ToString();
        foreach (var source in new[] { "SharpLink.Client", "SharpLink.Server" })
        {
            Ensure(activities.Any(activity =>
                activity.Source == source && activity.Status == ActivityStatusCode.Ok &&
                activity.Tags.TryGetValue("rpc.sharplink.contract_id", out var emittedContract) && emittedContract == contractId &&
                activity.Tags.TryGetValue("rpc.sharplink.method_id", out var emittedMethod) && emittedMethod == methodId),
                $"{source}: business activity must retain generated contract/method IDs, not the binding token");
        }
        Ensure(activities.Any(static activity =>
            activity.Status == ActivityStatusCode.Error),
            "failed stream activity");

        Ensure(measurements.Any(static value =>
            value.Name == "sharplink.connections.active" && value.Value > 0),
            "active connection increment");
        Ensure(measurements.Any(static value =>
            value.Name == "sharplink.connections.active" && value.Value < 0),
            "active connection decrement");
        Ensure(measurements.Any(static value =>
            value.Name == "sharplink.calls.started" && value.Value > 0),
            "calls started");
        Ensure(measurements.Any(static value =>
            value.Name == "sharplink.calls.failed" && value.Value > 0),
            "calls failed");
        Ensure(measurements.Any(static value =>
            value.Name == "sharplink.calls.duration" && value.Value >= 0),
            "call duration");
        Ensure(measurements.Any(static value =>
            value.Name == "sharplink.transport.bytes.sent" && value.Value > 0),
            "sent bytes");
        Ensure(measurements.Any(static value =>
            value.Name == "sharplink.transport.bytes.received" && value.Value > 0),
            "received bytes");
        Ensure(measurements.Any(static value =>
            value.Name == "sharplink.send.queue.bytes" && value.Value > 0),
            "send queue increment");
        Ensure(measurements.Any(static value =>
            value.Name == "sharplink.send.queue.bytes" && value.Value < 0),
            "send queue decrement");
        Ensure(measurements.Any(static value =>
            value.Name == "sharplink.requests.pending" && value.Value > 0),
            "pending request increment");
        Ensure(measurements.Any(static value =>
            value.Name == "sharplink.requests.pending" && value.Value < 0),
            "pending request decrement");
        Ensure(measurements.Any(static value =>
            value.Name == "sharplink.streams.active" && value.Value > 0),
            "active stream increment");
        Ensure(measurements.Any(static value =>
            value.Name == "sharplink.streams.active" && value.Value < 0),
            "active stream decrement");
    }

    private static async Task CaptureSharpLinkException(Task task)
    {
        try
        {
            await task.WaitAsync(TimeSpan.FromSeconds(3));
            throw new Exception("assert failed: expected SharpLinkException");
        }
        catch (SharpLinkException)
        {
        }
    }

    private static void Ensure(bool condition, string name)
    {
        if (!condition)
            throw new Exception($"assert failed: {name}");
    }

    private readonly record struct ActivitySnapshot(
        string Source,
        ActivityStatusCode Status,
        IReadOnlyDictionary<string, string?> Tags);

    private readonly record struct MetricMeasurement(string Name, double Value);

    private sealed class TelemetryHarness : IAsyncDisposable
    {
        private readonly CancellationTokenSource _serverCts;
        private readonly Task _serverTask;
        private readonly ISharpLinkServer _server;
        public ISharpLinkClient Client { get; }

        private TelemetryHarness(
            CancellationTokenSource serverCts,
            Task serverTask,
            ISharpLinkServer server,
            ISharpLinkClient client)
        {
            _serverCts = serverCts;
            _serverTask = serverTask;
            _server = server;
            Client = client;
        }

        public static async Task<TelemetryHarness> CreateAsync()
        {
            var cts = new CancellationTokenSource();
            var serverBuilder = SharpLinkServerBuilder.Create()
                .UseTcp(0, IPAddress.Loopback)

                .UseHeartbeat(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(2));
            var port = ((IPEndPoint)serverBuilder.Transport!.LocalEndPoint!).Port;
            var server = serverBuilder.Build();
            var serverTask = Task.Run(() => server.RunUntilStoppedAsync(cts.Token).AsTask(), CancellationToken.None);
            var client = SharpLinkClientBuilder.Create().DisableRequestTimeout()
                .UseTcp(IPAddress.Loopback.ToString(), port)

                .UseHeartbeat(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(2))
                .Build();
            await client.ConnectAsync(cts.Token);
            return new TelemetryHarness(cts, serverTask, server, client);
        }

        public async ValueTask DisposeAsync()
        {
            await Client.DisposeAsync();
            await _serverCts.CancelAsync();
            await _server.DisposeAsync();
            await Task.WhenAny(_serverTask, Task.Delay(1000, CancellationToken.None));
            _serverCts.Dispose();
        }
    }
}
