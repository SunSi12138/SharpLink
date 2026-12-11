using Microsoft.Extensions.Logging;
using SharpLink.Abstractions;
using SharpLink.Server;
using System.Diagnostics;
using System.IO.Pipelines;
using System.Linq;
using System.Threading.Tasks.Sources;

namespace SharpLink.UnitTests.Server;

public partial class SharpLinkServerInvocationTests
{
    [Test]
    [NotInParallel]
    // Activity-Off cases execute this same body through the standalone
    // ready-context probe, outside the test runner and its global listeners.
    // The in-process case checks both traced response-owner and traced wrapper paths.
    [Arguments(false, true, false)]
    public async Task ReadyInvocationPreservesBehaviorAcrossCompletionAndContextSchedules(
        bool completeDuringRegistration, bool tracing, bool inlineProducer)
    {
        await VerifyReadyRegistrationAsync(completeDuringRegistration, tracing, inlineProducer, foreignAmbient: false);
        if (tracing)
            await VerifyReadyRegistrationAsync(completeDuringRegistration, tracing, inlineProducer, foreignAmbient: true);
    }

    private static async Task VerifyReadyRegistrationAsync(
        bool completeDuringRegistration, bool tracing, bool inlineProducer, bool foreignAmbient)
    {
        // A full current span can use the response owner. A full span with
        // a different current Activity retains the independent observer.
        var stopped = 0;
        var stopAmbientMatches = 0;
        Activity? foreign = null;
        var activitySource = SharpLinkTelemetry.ServerActivitySource;
        using var listener = tracing ? new ActivityListener
        {
            ShouldListenTo = source => ReferenceEquals(source, activitySource),
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            SampleUsingParentId = static (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.AllData,
            ActivityStarted = _ =>
            {
                if (foreignAmbient)
                    foreign = new Activity("ready-race-foreign-ambient").Start();
            },
            ActivityStopped = activity =>
            {
                if (ReferenceEquals(Activity.Current, foreign ?? activity))
                    Interlocked.Increment(ref stopAmbientMatches);
                Interlocked.Increment(ref stopped);
                foreign?.Stop();
            },
        } : null;
        if (listener is not null)
            ActivitySource.AddActivityListener(listener);
        else
            Ensure(!SharpLinkTelemetry.ServerActivitySource.HasListeners(),
                "direct-source case requires an isolated Activity-Off process window");

        var ambient = new AsyncLocal<int>();
        using var logger = new SharpLinkServerRequestScopeReviewTests.ScopeCaptureLoggerFactory();
        var serviceLogger = logger.CreateLogger("ready-race");
        var observedAmbient = 0;
        var source = new ReadyRegistrationRaceSource(() =>
        {
            observedAmbient = ambient.Value;
            serviceLogger.LogWarning("ready invocation consumed");
            ambient.Value = 99;
        }, completeDuringRegistration, inlineProducer);
        var output = new Pipe();
        await using var harness = new ServerDispatchHarness(
            new SynchronouslyRespondingStub(() => source.Task, canOmitCallContext: true),
            output.Writer, 1024, loggerFactory: logger);
        source.IsReadyOwner = () => harness.Connection.CallCancellations.TryGetValue(746, out var state) &&
            state.HasReadyInvocationForDiagnostics;

        ambient.Value = 31;
        var launch = harness.LaunchDetached(746, ProtocolV2FrameFlags.HasReturn);
        Ensure(launch.IsCompletedSuccessfully, "read loop must not await the original handler");
        Ensure(source.RegisteredAfterHandoff == (!tracing || !foreignAmbient),
            $"response owner vs Activity wrapper registration; flags={source.Flags}, tracing={tracing}, foreign={foreignAmbient}");

        if (!completeDuringRegistration)
        {
            Ensure(source.IsReadyOwner(), "actual ready path is armed before external completion");
            Ensure(source.Consumptions == 0 && harness.GlobalActiveCalls == 1 &&
                harness.Connection.PreparedBindings.Snapshot().Users == 1,
                "source, physical call and binding remain owned");
        }

        ambient.Value = 72;
        if (!completeDuringRegistration)
            source.Complete();

        Ensure(SpinWait.SpinUntil(() => logger.Snapshot().DisposeCount == 1, TimeSpan.FromSeconds(5)),
            "completion must exit original scope");
        Ensure(source.Registrations == 1 && source.Consumptions == 1,
            $"one registration and consumption; flags={source.Flags}");
        // No fixed FlowExecutionContext flag contract: the source or its consumer
        // can carry the context. The externally visible context is what matters.
        Ensure((source.Flags & ValueTaskSourceOnCompletedFlags.UseSchedulingContext) == 0,
            $"response continuation must not depend on the caller scheduler; flags={source.Flags}");
        Ensure(observedAmbient == 31 && ambient.Value == 72,
            $"request ambient={observedAmbient}, producer ambient={ambient.Value}; flags={source.Flags}");
        var entry = logger.Logs.Single(log => log.Message == "ready invocation consumed");
        Ensure(entry.Scopes.Count(s => s == "RequestId:746") == 1,
            "the original request scope survives completion without duplicating");
        Ensure(!tracing || stopped == 1 && stopAmbientMatches == 1,
            "the original server Activity stops exactly once in the original observer ambient");
        Ensure(harness.GlobalActiveCalls == 0 && harness.Connection.ActiveCalls == 0 &&
               harness.Connection.PreparedBindings.Snapshot().Users == 0 &&
               !harness.Connection.CallCancellations.TryGetValue(746, out _),
            "completion releases all original owners");
        await harness.Session.FlushSendQueueAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        var read = await output.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        EnsureResponseFrame(read.Buffer, harness.Session.RuntimeContext.Protocol, 746,
            null, SynchronouslyRespondingStub.ResponseByte);
        output.Reader.AdvanceTo(read.Buffer.End);
        await output.Reader.CompleteAsync();
    }

    [Test]
    public async Task ReadyInvocationSuppressedContextKeepsOriginalFallback()
    {
        var source = new PayloadCompletionSource();
        var output = new Pipe();
        await using var harness = new ServerDispatchHarness(
            new SynchronouslyRespondingStub(() => source.Task, canOmitCallContext: true),
            output.Writer, 1024);
        using (ExecutionContext.SuppressFlow())
        {
            var launch = harness.LaunchDetached(747, ProtocolV2FrameFlags.HasReturn);
            Ensure(launch.IsCompletedSuccessfully, "detached fallback returns without waiting");
            Ensure(harness.Connection.CallCancellations.TryGetValue(747, out var state) &&
                !state.HasReadyInvocationForDiagnostics,
                "do not launch the explicit-capture path when flow is suppressed");
        }
        source.Complete();
        Ensure(SpinWait.SpinUntil(() => harness.GlobalActiveCalls == 0 &&
            harness.Connection.ActiveCalls == 0 && harness.Connection.PreparedBindings.Snapshot().Users == 0,
            TimeSpan.FromSeconds(5)), "fallback releases original owners");
        Ensure(source.Consumptions == 1 && !harness.Connection.CallCancellations.TryGetValue(747, out _),
            "fallback consumes exactly once");
        await harness.Session.FlushSendQueueAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        var read = await output.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        EnsureResponseFrame(read.Buffer, harness.Session.RuntimeContext.Protocol, 747,
            null, SynchronouslyRespondingStub.ResponseByte);
        output.Reader.AdvanceTo(read.Buffer.End);
        await output.Reader.CompleteAsync();
    }

    private sealed class ReadyRegistrationRaceSource(
        Action consume, bool completeDuringRegistration, bool inlineProducer) : IValueTaskSource
    {
        private ManualResetValueTaskSourceCore<bool> _core = new() { RunContinuationsAsynchronously = !inlineProducer };
        public int Registrations { get; private set; }
        public int Consumptions { get; private set; }
        public ValueTaskSourceOnCompletedFlags Flags { get; private set; }
        public Func<bool> IsReadyOwner { get; set; } = static () => false;
        public bool RegisteredAfterHandoff { get; private set; }
        public ValueTask Task => new(this, _core.Version);
        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);
        public void Complete() => _core.SetResult(true);

        public void OnCompleted(Action<object?> continuation, object? state, short token,
            ValueTaskSourceOnCompletedFlags flags)
        {
            Registrations++;
            Flags = flags;
            RegisteredAfterHandoff = IsReadyOwner();
            if (completeDuringRegistration)
                _core.SetResult(true);
            _core.OnCompleted(continuation, state, token, flags);
        }

        public void GetResult(short token)
        {
            Consumptions++;
            _core.GetResult(token);
            consume();
        }
    }
}
