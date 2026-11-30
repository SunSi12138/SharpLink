using System.IO.Pipelines;
using System.Threading.Tasks.Sources;

namespace SharpLink.UnitTests.Server;

public partial class SharpLinkServerInvocationTests
{
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task PayloadDispatchConsumesSourceBackedExecutorExactlyOnce(bool completedBeforeDispatchCheck)
    {
        var source = new PayloadCompletionSource();
        var output = new Pipe();
        await using var harness = new ServerDispatchHarness(
            new SynchronouslyRespondingStub(() =>
            {
                var completion = source.Task;
                if (completedBeforeDispatchCheck)
                    source.Complete();
                return completion;
            }), output.Writer, maxSendQueueBytes: 1024);

        var dispatch = harness.Dispatch(7, ProtocolV2FrameFlags.HasReturn);
        if (!completedBeforeDispatchCheck)
        {
            Ensure(!dispatch.IsCompleted && source.Consumptions == 0,
                "the pending executor stays owned by the dispatch awaiter");
            source.Complete();
        }
        await dispatch.AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        Ensure(source.Consumptions == 1 && harness.GlobalActiveCalls == 0 && harness.Connection.ActiveCalls == 0,
            "both completion schedules must consume once and release both call counters");

        await harness.Session.FlushSendQueueAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        var read = await output.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        EnsureResponseFrame(read.Buffer, harness.Session.RuntimeContext.Protocol, 7, null,
            SynchronouslyRespondingStub.ResponseByte);
        output.Reader.AdvanceTo(read.Buffer.End);
        await output.Reader.CompleteAsync();
    }

    private sealed class PayloadCompletionSource : IValueTaskSource
    {
        private ManualResetValueTaskSourceCore<bool> _core = new() { RunContinuationsAsynchronously = true };
        public int Consumptions { get; private set; }
        public ValueTask Task => new(this, _core.Version);
        public void Complete() => _core.SetResult(true);

        public void GetResult(short token)
        {
            _core.GetResult(token);
            Consumptions++;
        }

        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token,
            ValueTaskSourceOnCompletedFlags flags) => _core.OnCompleted(continuation, state, token, flags);
    }
}
