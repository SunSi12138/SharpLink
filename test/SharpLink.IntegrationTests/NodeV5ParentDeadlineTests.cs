using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    private sealed class ParentSamplingClock : TimeProvider
    {
        private readonly ManualTimeProvider _timers = new();
        internal long Now;
        internal Action? AfterSample;

        public override long TimestampFrequency => 1_000_000_000;
        public override long GetTimestamp()
        {
            var now = Now;
            Interlocked.Exchange(ref AfterSample, null)?.Invoke();
            return now;
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            => _timers.CreateTimer(callback, state, dueTime, period);
    }

    [Test]
    [Arguments(true, 60, 0)]
    [Arguments(true, 100, 0)]
    [Arguments(true, 0, 99)]
    [Arguments(false, 60, 0)]
    [Arguments(false, 100, 0)]
    public async Task ChildUnaryKeepsParentBoundaryAcrossClockSampling(bool shared, int pauseMs, int elapsedNs)
    {
        var child = new ParentSamplingClock();
        var source = shared ? child : new ParentSamplingClock { Now = 9_000_000_000 };
        await using var node = SharpLinkNode.CreateBuilder().ConfigureRuntime(b => b.UseTimeProvider(child)).Build();
        RpcDeadline observed = default;
        await node.ReplaceInterceptorsAsync([SharpLinkInterceptorRegistration.Around<int, int>((value, context, _) =>
        {
            observed = context.Call.Deadline;
            return new(value);
        })], outbound: true);
        await node.StartAsync();
        var channel = new PeerChannel(node, static () => [], new(1, default, []), null);
        var method = new RpcMethodDescriptor(1, 1, RpcMethodKind.Unary, true, false, false, null);
        var codec = channel.RuntimeContext.Codecs.GetCodec<int>();
        var parent = new SharpLinkParentDeadline(RpcDeadline.Create(TimeSpan.FromMilliseconds(100), source), source);
        source.Now += elapsedNs;
        // Simulate preemption between reading the parent and returning its timestamp.
        source.AfterSample = () =>
        {
            child.Now += pauseMs * 1_000_000L;
            if (!shared) source.Now += pauseMs * 1_000_000L;
        };
        Task<int> Invoke() => channel.InvokeUnaryAsync(method, 42, codec, codec, null, parentDeadline: parent).AsTask();
        if (pauseMs == 100)
        {
            await ExpectAsync<SharpLinkException>(Invoke, e => e.Code == SharpLinkErrorCode.DeadlineExceeded);
            Check(!observed.HasValue, "A child entered its interceptor after the parent expired.");
            return;
        }

        Check(await Invoke() == 42 && observed.Timestamp == 100_000_000,
            "Sampling or rounding extended the parent deadline.");
    }
}
