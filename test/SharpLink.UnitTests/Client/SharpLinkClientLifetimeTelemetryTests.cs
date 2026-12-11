using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Threading;
using SharpLink.Abstractions;
using SharpLink.Client;
using SharpLink.Runtime;
using SharpLink.Sdk;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.UnitTests.Client;

public class SharpLinkClientLifetimeTelemetryTests
{
    private const string LifetimeSourceTag = "rpc.sharplink.lifetime_source";

    [Test]
    [NotInParallel("client-lifetime-telemetry")]
    public async Task RecommendedClientTimeoutShouldTagLogicalCall()
    {
        var source = await CaptureLifetimeSourceAsync(
            builder => builder.UseRequestTimeout(),
            Method(methodId: 901));

        Ensure(source == "client_recommended_timeout", "recommended timeout lifetime source");
    }

    [Test]
    [NotInParallel("client-lifetime-telemetry")]
    public async Task CustomClientTimeoutShouldTagLogicalCall()
    {
        var source = await CaptureLifetimeSourceAsync(
            builder => builder.UseRequestTimeout(TimeSpan.FromSeconds(17)),
            Method(methodId: 902));

        Ensure(source == "client_custom_timeout", "custom timeout lifetime source");
    }

    [Test]
    [NotInParallel("client-lifetime-telemetry")]
    public async Task MethodTimeoutShouldOverrideClientLifetimeSource()
    {
        var source = await CaptureLifetimeSourceAsync(
            builder => builder.UseRequestTimeout(),
            Method(methodId: 903, timeout: TimeSpan.FromSeconds(11)));

        Ensure(source == "method_timeout", "method timeout lifetime source");
    }

    [Test]
    [NotInParallel("client-lifetime-telemetry")]
    public async Task InheritedTimeBudgetShouldTagEffectiveHardCap()
    {
        var source = await CaptureLifetimeSourceAsync(
            builder => builder.UseRequestTimeout(TimeSpan.FromSeconds(30)),
            Method(methodId: 904),
            static () =>
            {
                var provider = TimeProvider.System;
                var deadline = RpcDeadline.Create(TimeSpan.FromSeconds(5), provider);
                return SharpLinkCallContext.Push(new SharpLinkCallContextSnapshot(
                    "parent",
                    null,
                    deadline,
                    provider));
            });

        Ensure(source == "inherited_time_budget", "inherited time budget lifetime source");
    }

    [Test]
    [NotInParallel("client-lifetime-telemetry")]
    public async Task ExpiredInheritedTimeBudgetShouldEmitFailedLogicalCallBeforeDispatch()
    {
        var method = Method(methodId: 907);
        Activity? logicalActivity = null;
        using var listener = new ActivityListener
        {
            ShouldListenTo = static source => source.Name == "SharpLink.Client",
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) =>
                ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                if (activity.DisplayName == "sharplink.rpc" &&
                    string.Equals(
                        activity.GetTagItem("rpc.sharplink.method_id")?.ToString(),
                        method.MethodId.ToString(),
                        StringComparison.Ordinal))
                {
                    logicalActivity = activity;
                }
            }
        };
        ActivitySource.AddActivityListener(listener);

        var transport = new TestClientTransportFactory();
        await using var client = ClientBuilderTestHelper.Build(
            transport,
            builder => builder.UseRequestTimeout());

        var provider = new ManualTimeProvider();
        var deadline = RpcDeadline.Create(TimeSpan.FromSeconds(1), provider);
        provider.AdvanceWithoutRunningTimers(TimeSpan.FromSeconds(2));
        using var parent = SharpLinkCallContext.Push(new SharpLinkCallContextSnapshot(
            "parent",
            null,
            deadline,
            provider));

        var channel = (SharpLinkClient)client;
        var request = default(RpcEmptyRequest);
        SharpLinkException? failure = null;
        try
        {
            _ = await channel.InvokeUnary(
                method,
                in request,
                RpcEmptyRequestCodec.Instance,
                channel.RuntimeContext.Codecs.GetCodec<int>(),
                metadata: null,
                cancellationToken: default,
                SharpLinkClient.PreparedBindingSite.Unprepared);
        }
        catch (SharpLinkException exception)
        {
            failure = exception;
        }

        // The client is intentionally not connected. If the expired inherited budget leaked past
        // call-control resolution, dispatch would fail as unavailable instead of DeadlineExceeded.
        Ensure(failure?.Code == SharpLinkErrorCode.DeadlineExceeded,
            "expired inherited time budget should terminate before dispatch");
        var activity = logicalActivity ?? throw new Exception(
            "expired inherited time budget should emit a logical client activity");
        Ensure(activity.GetTagItem(LifetimeSourceTag)?.ToString() == "inherited_time_budget",
            "expired inherited time budget lifetime source");
        Ensure(activity.Status == ActivityStatusCode.Error,
            "expired inherited time budget logical activity should fail");
    }

    [Test]
    [NotInParallel("client-lifetime-telemetry")]
    public async Task DroppedLogicalActivityShouldNotTagAmbientParent()
    {
        using var listener = new ActivityListener
        {
            ShouldListenTo = static source => source.Name == "SharpLink.Client",
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.None
        };
        ActivitySource.AddActivityListener(listener);

        using var parent = new Activity("ambient-parent").Start();
        var transport = new TestClientTransportFactory();
        await using var client = ClientBuilderTestHelper.Build(
            transport,
            builder => builder.UseRequestTimeout());
        await client.ConnectAsync();

        await InvokeUnaryAsync(client, transport, Method(methodId: 905));

        Ensure(parent.GetTagItem(LifetimeSourceTag) is null,
            "a sampled-out logical call must not write its lifetime source onto the ambient parent activity");
    }

    [Test]
    [NotInParallel("client-lifetime-telemetry")]
    public void PropagationOnlyCallScopeShouldNotCollectLifetimeSource()
    {
        using var activity = new Activity("propagation-only")
        {
            IsAllDataRequested = false
        };
        activity.Start();

        var scope = new SharpLinkTelemetry.CallScope(
            "client",
            Method(methodId: 906),
            activity,
            started: 0);
        scope.SetTag(LifetimeSourceTag, "client_recommended_timeout");

        Ensure(activity.GetTagItem(LifetimeSourceTag) is null,
            "a propagation-only call scope must not collect the lifetime source tag");
    }

    [Test]
    [NotInParallel]
    public async Task PendingObservedUnaryCompletesOnceForSuccessErrorAndCancellation()
    {
        var method = Method(908);
        var stopped = new List<(ActivityStatusCode Status, string? Description)>();
        using var activities = new ActivityListener
        {
            ShouldListenTo = static source => source.Name == "SharpLink.Client",
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            SampleUsingParentId = static (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (activity.DisplayName == "sharplink.rpc" && Equals(activity.GetTagItem("rpc.sharplink.method_id"), method.MethodId))
                    stopped.Add((activity.Status, activity.StatusDescription));
            }
        };
        ActivitySource.AddActivityListener(activities);
        var measurements = new List<string>();
        using var meter = new MeterListener
        {
            InstrumentPublished = static (instrument, observer) =>
            {
                if (instrument.Meter.Name == "SharpLink" && instrument.Name is "sharplink.calls.completed" or "sharplink.calls.failed")
                    observer.EnableMeasurementEvents(instrument);
            }
        };
        meter.SetMeasurementEventCallback<long>((instrument, _, tags, _) =>
        {
            foreach (var tag in tags)
                if (tag.Key == "rpc.sharplink.method_id" && Equals(tag.Value, method.MethodId))
                    measurements.Add(instrument.Name);
        });

        var transport = new TestClientTransportFactory(ProtocolV2Capabilities.CancellationReason);
        await using var client = ClientBuilderTestHelper.Build(transport, builder => builder.UseRequestTimeout());
        await client.ConnectAsync();
        var prepared = await ClientInvokerTestHelper.PrepareAsync(client, transport);
        await VerifyAsync(null);
        await VerifyAsync(SharpLinkErrorCode.Unavailable);
        await VerifyAsync(SharpLinkErrorCode.Cancelled);
        activities.Dispose();
        meter.Dispose();
        await VerifyMetricsOnlyRetryAsync();

        async Task VerifyAsync(SharpLinkErrorCode? outcome)
        {
            var previous = stopped.Count;
            using var cancellation = new CancellationTokenSource();
            var request = default(RpcEmptyRequest);
            var pending = client.InvokeUnary(method, in request, RpcEmptyRequestCodec.Instance,
                client.RuntimeContext.Codecs.GetCodec<int>(), metadata: null, cancellation.Token, prepared);
            var sent = await transport.Connection.WaitForSentPacket(ProtocolV2FrameType.Request).WaitAsync(TimeSpan.FromSeconds(5));
            Ensure(!pending.IsCompleted && stopped.Count == previous, "the response and its observer must really be pending");
            if (previous == 0)
                meter.Start(); // Attach after the first logical call starts.
            var completion = pending.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            if (outcome == SharpLinkErrorCode.Cancelled)
            {
                cancellation.Cancel();
                await SharpLinkClientRetrySharedSupport.EnsureThrows<OperationCanceledException>(completion);
            }
            else if (outcome is { } code)
            {
                await SharpLinkClientRetrySharedSupport.InjectErrorAsync(transport, sent, code);
                var error = await SharpLinkClientRetrySharedSupport.EnsureThrows<SharpLinkException>(completion);
                Ensure(error.Code == code, "the observer must propagate the remote service code");
            }
            else
            {
                await transport.Connection.InjectInt32ResponseAsync(unchecked((long)sent.RequestId), 73);
                Ensure(await completion == 73, "the observer must propagate the original typed value");
            }
            Ensure(stopped.Count == previous + 1 &&
                   stopped[previous] == (outcome is null ? ActivityStatusCode.Ok : ActivityStatusCode.Error, outcome?.ToString()),
                "the logical activity must stop once with the corresponding status before the result is delivered");
            Ensure(measurements.Count == previous + 1 &&
                   measurements[previous] == (outcome is null ? "sharplink.calls.completed" : "sharplink.calls.failed"),
                "the current meter listener must receive exactly one matching terminal measurement");
        }
    }

    private static async Task VerifyMetricsOnlyRetryAsync()
    {
        var method = new RpcMethodDescriptor(
            ContractId: 1, MethodId: 909, Kind: RpcMethodKind.Unary,
            HasResponsePayload: true, HasClientStreams: false,
            HasMethodTimeout: false, MethodTimeout: null, IsIdempotent: true);
        // A sampler that declines all activities must still select metrics-only observation.
        using var declined = new ActivityListener
        {
            ShouldListenTo = static source => source.Name == "SharpLink.Client",
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.None,
            SampleUsingParentId = static (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.None
        };
        ActivitySource.AddActivityListener(declined);

        var ambient = new AsyncLocal<string?> { Value = "caller" };
        var started = 0;
        var completed = 0;
        var failed = 0;
        var active = 0;
        using var listener = new MeterListener
        {
            InstrumentPublished = static (instrument, owner) =>
            {
                if (instrument.Meter.Name == "SharpLink" && instrument.Name is
                    "sharplink.calls.started" or "sharplink.calls.completed" or
                    "sharplink.calls.failed" or "sharplink.calls.active")
                    owner.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            foreach (var tag in tags)
            {
                if (tag.Key != "rpc.sharplink.method_id" || !Equals(tag.Value, method.MethodId))
                    continue;
                switch (instrument.Name)
                {
                    case "sharplink.calls.started": Interlocked.Increment(ref started); break;
                    case "sharplink.calls.completed": Interlocked.Increment(ref completed); break;
                    case "sharplink.calls.failed": Interlocked.Increment(ref failed); break;
                    case "sharplink.calls.active": Interlocked.Add(ref active, checked((int)value)); break;
                }
                ambient.Value = "meter-callback";
                break;
            }
        });
        listener.Start();

        var transport = new TestClientTransportFactory(ProtocolV2Capabilities.CancellationReason);
        await using var client = ClientBuilderTestHelper.Build(transport, builder =>
        {
            builder.UseRequestTimeout();
            builder.UseRetry(options =>
            {
                options.MaxAttempts = 2;
                options.InitialBackoff = TimeSpan.Zero;
                options.MaxBackoff = TimeSpan.Zero;
                options.JitterRatio = 0;
            });
        });
        await client.ConnectAsync();
        var prepared = await ClientInvokerTestHelper.PrepareAsync(client, transport);

        // First-attempt success, actual immediate retry, terminal error, caller cancellation.
        for (var scenario = 0; scenario < 4; scenario++)
        {
            using var cancellation = new CancellationTokenSource();
            var request = default(RpcEmptyRequest);
            var pending = client.InvokeUnary(method, in request, RpcEmptyRequestCodec.Instance,
                client.RuntimeContext.Codecs.GetCodec<int>(), metadata: null, cancellation.Token, prepared);
            Ensure(ambient.Value == "caller", "retry launch restores caller ExecutionContext");
            var sent = await transport.Connection.WaitForSentPacket(ProtocolV2FrameType.Request)
                .WaitAsync(TimeSpan.FromSeconds(5));
            Ensure(!pending.IsCompleted, "metrics-only retry must genuinely suspend");
            var result = pending.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            if (scenario == 1)
            {
                await SharpLinkClientRetrySharedSupport.InjectErrorAsync(transport, sent, SharpLinkErrorCode.Unavailable);
                sent = await transport.Connection.WaitForSentPacket(ProtocolV2FrameType.Request)
                    .WaitAsync(TimeSpan.FromSeconds(5));
            }
            if (scenario < 2)
            {
                await transport.Connection.InjectInt32ResponseAsync(unchecked((long)sent.RequestId), 73);
                Ensure(await result == 73, "metrics-only retry result");
            }
            else if (scenario == 2)
            {
                await SharpLinkClientRetrySharedSupport.InjectErrorAsync(transport, sent, SharpLinkErrorCode.ResourceExhausted);
                var error = await SharpLinkClientRetrySharedSupport.EnsureThrows<SharpLinkException>(result);
                Ensure(error.Code == SharpLinkErrorCode.ResourceExhausted, "original error code");
            }
            else
            {
                cancellation.Cancel();
                var error = await SharpLinkClientRetrySharedSupport.EnsureThrows<OperationCanceledException>(result);
                Ensure(error.CancellationToken == cancellation.Token, "original caller cancellation token");
            }
            Ensure(Volatile.Read(ref started) == scenario + 1 &&
                Volatile.Read(ref completed) == Math.Min(scenario + 1, 2) &&
                Volatile.Read(ref failed) == Math.Max(scenario - 1, 0) &&
                Volatile.Read(ref active) == 0, "exactly one balanced terminal metric per logical retry");
            Ensure(((ISharpLinkClientDrainInspector)client).ActiveCallCount == 0,
                "logical invocation releases after terminal observation");
            Ensure(ambient.Value == "caller", "terminal Meter callback restores caller context");
        }
    }

    private static async Task<string?> CaptureLifetimeSourceAsync(
        Action<SharpClientBuilder> configure,
        RpcMethodDescriptor method,
        Func<IDisposable>? pushParent = null)
    {
        string? lifetimeSource = null;
        using var listener = new ActivityListener
        {
            ShouldListenTo = static source => source.Name == "SharpLink.Client",
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) =>
                ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                if (activity.DisplayName == "sharplink.rpc" &&
                    string.Equals(
                        activity.GetTagItem("rpc.sharplink.method_id")?.ToString(),
                        method.MethodId.ToString(),
                        StringComparison.Ordinal))
                {
                    lifetimeSource = activity.GetTagItem(LifetimeSourceTag)?.ToString();
                }
            }
        };
        ActivitySource.AddActivityListener(listener);

        var transport = new TestClientTransportFactory();
        await using var client = ClientBuilderTestHelper.Build(transport, configure);
        await client.ConnectAsync();
        using var parent = pushParent?.Invoke();

        await InvokeUnaryAsync(client, transport, method);
        return lifetimeSource;
    }

    private static async Task InvokeUnaryAsync(
        SharpLinkClient client,
        TestClientTransportFactory transport,
        RpcMethodDescriptor method)
    {
        var channel = (SharpLinkClient)client;
        var request = default(RpcEmptyRequest);
        var prepared = await ClientInvokerTestHelper.PrepareAsync(client, transport);
        var invocation = channel.InvokeUnary(
            method,
            in request,
            RpcEmptyRequestCodec.Instance,
            channel.RuntimeContext.Codecs.GetCodec<int>(),
            metadata: null,
            cancellationToken: default,
            prepared).AsTask();
        var sent = await transport.Connection.WaitForSentFrame(ProtocolV2FrameType.Request);
        await transport.Connection.InjectInt32ResponseAsync(unchecked((long)sent.Header.RequestId));
        Ensure(await invocation == 0, "telemetry test response");
    }

    private static RpcMethodDescriptor Method(int methodId, TimeSpan? timeout = null)
        => new(
            ContractId: 1,
            MethodId: methodId,
            Kind: RpcMethodKind.Unary,
            HasResponsePayload: true,
            HasClientStreams: false,
            HasMethodTimeout: timeout.HasValue,
            MethodTimeout: timeout);

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new Exception(message);
    }
}
