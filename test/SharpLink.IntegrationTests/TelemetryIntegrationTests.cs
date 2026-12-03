using System.Collections.Concurrent;
using System.Diagnostics.Metrics;

namespace SharpLink.IntegrationTests;

[NotInParallel]
public class TelemetryIntegrationTests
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
    }

    [Test]
    public async Task PreparedRpcShouldReuseNumericMetricIdentityAcrossCalls()
    {
        var load = SharpLinkAssemblyManifestLoader.TryLoad(typeof(IInterceptorTestService).Assembly, out var manifest);
        Ensure(load.Succeeded, "generated telemetry contract manifest");
        var contract = manifest!.Contracts.Single(item => item.ContractType == typeof(IInterceptorTestService));
        var unary = contract.Methods.Single(item => item.Name == nameof(IInterceptorTestService.DescribeNumberAsync));
        await using var harness = await TelemetryHarness.CreateAsync();
        var service = await harness.Client.PrepareTestServiceAsync<IInterceptorTestService>();
        // Attach after Prepare: registered identity must also support late subscription.
        var observations = new ConcurrentQueue<(string Side, object Contract, object Method)>();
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
            if (side is not null && contractTag is long contractId && contractId == contract.ContractId &&
                methodTag is long methodId && methodId == unary.MethodId)
                observations.Enqueue((side, contractTag, methodTag));
        });
        listener.Start();

        Ensure(await service.DescribeNumberAsync(4) == 5, "first unary result");
        Ensure(await service.DescribeNumberAsync(5) == 6, "second unary result");
        foreach (var side in new[] { "client", "server" })
        {
            var calls = observations.Where(item => item.Side == side).ToArray();
            Ensure(calls.Length == 2, $"{side}: exactly two started measurements with numeric IDs");
            Ensure(ReferenceEquals(calls[0].Contract, calls[1].Contract) &&
                   ReferenceEquals(calls[0].Method, calls[1].Method),
                $"{side}: separate calls must reuse their registered numeric tag objects");
        }
    }

    [Test]
    public async Task MetricsOnlyCallsShouldReleaseLogicalOwnerAndRestoreCallerContext()
    {
        await using var harness = await TelemetryHarness.CreateAsync();
        var service = await harness.Client.PrepareTestServiceAsync<IInterceptorTestService>();
        var drain = (ISharpLinkClientDrainInspector)harness.Client;
        var ambient = new AsyncLocal<string?> { Value = "caller" };
        var started = 0;
        var completed = 0;
        var failed = 0;
        var active = 0L;
        var duration = 0;
        var terminalWithoutOwner = 0;

        using var listener = new MeterListener();
        listener.InstrumentPublished = static (instrument, owner) =>
        {
            if (ReferenceEquals(instrument.Meter, SharpLinkTelemetry.Meter) &&
                instrument.Name is "sharplink.calls.started" or "sharplink.calls.completed" or
                    "sharplink.calls.failed" or "sharplink.calls.active" or "sharplink.calls.duration")
                owner.EnableMeasurementEvents(instrument);
        };
        static bool IsClient(ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            foreach (var tag in tags)
                if (tag.Key == "rpc.side" && tag.Value is "client")
                    return true;
            return false;
        }
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            if (!IsClient(tags))
                return;
            switch (instrument.Name)
            {
                case "sharplink.calls.started":
                    Interlocked.Increment(ref started);
                    // Meter callbacks are synchronous and application-owned. The launch
                    // must restore the caller's context even when no span is sampled.
                    ambient.Value = "listener";
                    break;
                case "sharplink.calls.completed":
                    if (drain.ActiveCallCount != 1)
                        Interlocked.Increment(ref terminalWithoutOwner);
                    Interlocked.Increment(ref completed);
                    break;
                case "sharplink.calls.failed":
                    if (drain.ActiveCallCount != 1)
                        Interlocked.Increment(ref terminalWithoutOwner);
                    Interlocked.Increment(ref failed);
                    break;
                case "sharplink.calls.active":
                    Interlocked.Add(ref active, value);
                    break;
            }
        });
        listener.SetMeasurementEventCallback<double>((instrument, _, tags, _) =>
        {
            if (instrument.Name == "sharplink.calls.duration" && IsClient(tags))
                Interlocked.Increment(ref duration);
        });
        listener.Start();

        InterceptorTestService.ResetDelayedCall();
        var delayed = service.DelayedAsync();
        try
        {
            Ensure(ambient.Value == "caller", "metrics launch restores caller ExecutionContext");
            await InterceptorTestService.DelayedCallStarted.WaitAsync(TimeSpan.FromSeconds(3));
            Ensure(!delayed.IsCompleted && drain.ActiveCallCount == 1 && Volatile.Read(ref active) == 1,
                "a suspended call retains one logical owner and active metric");
        }
        finally
        {
            InterceptorTestService.ReleaseDelayedCall();
        }
        Ensure(await delayed == 42, "suspended unary returns the original result");
        Ensure(drain.ActiveCallCount == 0 && Volatile.Read(ref active) == 0,
            "suspended success releases logical owner before returning");
        Ensure(ambient.Value == "caller", "metrics completion restores caller ExecutionContext");

        await CaptureSharpLinkException(service.FailAsync().AsTask());
        Ensure(drain.ActiveCallCount == 0 && Volatile.Read(ref active) == 0,
            "failure releases logical owner before returning");
        await service.NotifyAsync(1);
        Ensure(drain.ActiveCallCount == 0 && Volatile.Read(ref active) == 0,
            "OneWay releases logical owner before returning");
        Ensure(await service.SumStreamAsync(Values(), CancellationToken.None) == 3,
            "client streaming preserves original result");
        Ensure(drain.ActiveCallCount == 0 && Volatile.Read(ref active) == 0,
            "client streaming releases logical owner before returning");

        Ensure(Volatile.Read(ref started) == 4 && Volatile.Read(ref completed) == 3 &&
            Volatile.Read(ref failed) == 1 && Volatile.Read(ref duration) == 4 &&
            Volatile.Read(ref terminalWithoutOwner) == 0,
            "each call records exactly one terminal outcome and duration before releasing its logical owner");
        Ensure(ambient.Value == "caller", "all metrics-only launches preserve caller context");

        static async IAsyncEnumerable<int> Values()
        {
            yield return 1;
            await Task.Yield();
            yield return 2;
        }
    }

    [Test]
    public async Task RpcShouldPublishActivitiesAndRequiredMetrics()
    {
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
            var client = SharpClientBuilder.Create().DisableRequestTimeout()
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
