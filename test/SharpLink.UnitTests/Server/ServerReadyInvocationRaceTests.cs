using Microsoft.Extensions.Logging;
using SharpLink.Server;
using System.IO.Pipelines;
using System.Linq;
using System.Threading.Tasks.Sources;

namespace SharpLink.UnitTests.Server;

public partial class SharpLinkServerInvocationTests
{
    [Test]
    public async Task ReadyInvocationCompletionRacingRegistrationConsumesOnceUnderOriginalScope()
    {
        var ambient = new AsyncLocal<int>();
        using var logger = new SharpLinkServerRequestScopeReviewTests.ScopeCaptureLoggerFactory();
        var serviceLogger = logger.CreateLogger("ready-race");
        var observedAmbient = 0;
        var source = new ReadyRegistrationRaceSource(() =>
        {
            observedAmbient = ambient.Value;
            serviceLogger.LogWarning("ready invocation consumed");
            ambient.Value = 99;
        });
        var output = new Pipe();
        await using var harness = new ServerDispatchHarness(
            new SynchronouslyRespondingStub(() => source.Task, canOmitCallContext: true),
            output.Writer, 1024, loggerFactory: logger);
        ambient.Value = 31;
        var launch = harness.LaunchDetached(746, ProtocolV2FrameFlags.HasReturn);
        Ensure(launch.IsCompletedSuccessfully, "read loop must not await the original handler");
        ambient.Value = 72;
        Ensure(SpinWait.SpinUntil(() => logger.Snapshot().DisposeCount == 1, TimeSpan.FromSeconds(5)),
            "registration-race completion must exit original scope");
        Ensure(source.Registrations == 1 && source.Consumptions == 1, "one registration and one consumption");
        Ensure(source.Flags == ValueTaskSourceOnCompletedFlags.FlowExecutionContext,
            "ready owner must register without capturing a scheduler");
        Ensure(observedAmbient == 31 && ambient.Value == 72,
            "response helper preserves captured context and does not mutate the caller");
        var entry = logger.Logs.Single(log => log.Message == "ready invocation consumed");
        Ensure(entry.Scopes.Contains("RequestId:746"), "the original request scope survives the registration race");
        Ensure(harness.GlobalActiveCalls == 0 && harness.Connection.ActiveCalls == 0 &&
               harness.Connection.NStudyBindings.Snapshot().Users == 0 &&
               !harness.Connection.CallCancellations.TryGetValue(746, out _),
            "racing completion releases all original owners");
        await harness.Session.FlushSendQueueAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        var read = await output.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        EnsureResponseFrame(read.Buffer, harness.Session.RuntimeContext.Protocol, 746,
            null, SynchronouslyRespondingStub.ResponseByte);
        output.Reader.AdvanceTo(read.Buffer.End);
        await output.Reader.CompleteAsync();
    }

    private sealed class ReadyRegistrationRaceSource(Action consume) : IValueTaskSource
    {
        private ManualResetValueTaskSourceCore<bool> _core = new() { RunContinuationsAsynchronously = true };
        public int Registrations { get; private set; }
        public int Consumptions { get; private set; }
        public ValueTaskSourceOnCompletedFlags Flags { get; private set; }
        public ValueTask Task => new(this, _core.Version);
        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token,
            ValueTaskSourceOnCompletedFlags flags)
        {
            Registrations++;
            Flags = flags;
            // Deliberately publish between the consumer's pending check and the
            // source's registration, exercising the completion-before-registration race.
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
