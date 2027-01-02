using System.IO.Pipelines;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    private sealed class InboundBudgetClock : TimeProvider
    {
        internal readonly ManualTimeProvider Time = new();
        internal Action<TimerCallback, object?>? Creating;
        public override long TimestampFrequency => Time.TimestampFrequency;
        public override long GetTimestamp() => Time.GetTimestamp();
        public override DateTimeOffset GetUtcNow() => Time.GetUtcNow();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (state is DeadlineCancellation) Interlocked.Exchange(ref Creating, null)?.Invoke(callback, state);
            return Time.CreateTimer(callback, state, dueTime, period);
        }
    }

    private sealed class DelayedTimerClock : TimeProvider
    {
        internal readonly ManualTimeProvider Time = new();
        public override long TimestampFrequency => Time.TimestampFrequency;
        public override long GetTimestamp() => Time.GetTimestamp();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = Time.CreateTimer(callback, state, dueTime, period);
            // The timer is already ticking before its handle reaches the caller.
            Time.Advance(TimeSpan.FromMilliseconds(10));
            return new DelayedChange(Time, timer);
        }

        private sealed class DelayedChange(ManualTimeProvider clock, ITimer timer) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                clock.Advance(TimeSpan.FromMilliseconds(20));
                return timer.Change(dueTime, period);
            }

            public void Dispose() => timer.Dispose();
            public ValueTask DisposeAsync() => timer.DisposeAsync();
        }
    }

    [Test]
    public void InboundTimerCorrectionCannotPostponeAnAlreadyArmedTick()
    {
        var clock = new DelayedTimerClock();
        var limit = TimeSpan.FromMilliseconds(100);
        var deadline = RpcDeadline.Create(limit, clock);
        using (var stop = new DeadlineCancellation(Timeout.InfiniteTimeSpan, clock, default))
        {
            stop.ArmInbound(deadline, clock);
            clock.Time.Advance(TimeSpan.FromTicks(limit.Ticks - clock.GetTimestamp() - 1));
            Check(!stop.Token.IsCancellationRequested, "The inbound timer fired early.");
            clock.Time.Advance(TimeSpan.FromTicks(1));
            Check(stop.Token.IsCancellationRequested && stop.TimedOut, "Correction postponed an armed deadline.");
        }
        Check(clock.Time.ActiveTimerCount == 0, "An inbound deadline timer survived cleanup.");
    }

    [Test]
    [Arguments(0)]
    [Arguments(37)]
    public async Task InboundTimerKeepsTheExactNodeDeadlineAcrossDispatchAndSetup(int setupMs)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var requests = new Pipe();
        var replies = new Pipe();
        var clock = new InboundBudgetClock();
        await using var remote = new DrainPipe(replies, requests);
        await using var node = SharpLinkNode.CreateBuilder().ConfigureRuntime(b => b.UseTimeProvider(clock))
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(requests, replies))).AllowAnonymous("wire").Build();
        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var counter = new Counter(1)
        {
            Nested = async (value, token) =>
            {
                entered.TrySetResult(token);
                await release.Task.WaitAsync(ct);
                return value;
            }
        };
        await using var service = await node.CreateServiceAsync<INodeV5Counter>(counter, Expose.On("wire"), ct);
        var wire = new WirePeer(remote, ct);
        await using var peer = await OpenBudgetPeerAsync(node, wire, ct);
        await BindInboundAsync(wire, node.ResolveContract(typeof(INodeV5Counter)).Contract, nameof(INodeV5Counter.Add));

        var limit = TimeSpan.FromMilliseconds(100);
        var setup = TimeSpan.FromMilliseconds(setupMs);
        clock.Creating = (_, _) => clock.Time.Advance(setup);
        try
        {
            await wire.WriteAsync(4, 1, 1, [.. I64(0x1000001), .. I64(limit.Ticks), 0, 0, .. I32(41)]);
            var token = await entered.Task.WaitAsync(ct);
            Check(clock.Time.GetTimestamp() == setup.Ticks, "Unexpected node time at service entry.");
            clock.Time.Advance(limit - setup - TimeSpan.FromTicks(1));
            Check(!token.IsCancellationRequested, "The frozen node budget lost time during dispatch.");
            clock.Time.Advance(TimeSpan.FromTicks(1));
            Check(token.IsCancellationRequested, "Timer creation extended the request budget.");
            (await wire.ReadAsync(5, 1, 1)).End([13, 0, 0, 0, 0, 0, 0, 0]);
            Check(node.AdmissionSnapshot.Active == 1, "Timeout released a running handler.");
        }
        finally { release.TrySetResult(); }
        await FinishInboundWireAsync(peer, wire, ct);
        Check(node.AdmissionSnapshot == default, "The physical handler retained a lease.");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task InboundTimerCreationFailurePreservesTheFirstTerminalAndReceiveBudget(bool timeout)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var requests = new Pipe();
        var replies = new Pipe();
        var clock = new InboundBudgetClock();
        await using var remote = new DrainPipe(replies, requests);
        await using var node = SharpLinkNode.CreateBuilder().ConfigureRuntime(b => b.UseTimeProvider(clock))
            .UseLimits(new() { MaxPayloadBytes = 256, ReceiveBytes = 256 })
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(requests, replies))).AllowAnonymous("wire").Build();
        await using var service = await node.CreateServiceAsync<INodeV5Counter>(new Counter(1), Expose.On("wire"), ct);
        var wire = new WirePeer(remote, ct);
        await node.StartAsync(ct);
        var opening = node.OpenSessionAsync("wire", ct);
        byte[] hello = [.. WireHello(3), 1, 0, 0, 0, 0, 0];
        BinaryPrimitives.WriteInt32LittleEndian(hello.AsSpan(18), node.Limits.MaxPayloadBytes);
        BinaryPrimitives.WriteInt32LittleEndian(hello.AsSpan(22), node.Limits.ReceiveBytes);
        (await wire.ReadAsync(0, 0, 0)).End(hello);
        await wire.WriteAsync(1, 0, 0, hello);
        (await wire.ReadAsync(16, 0, 0)).End([3, 0, 0, 0, 0, 0]);
        await wire.QueryAsync(1, 0, 3, []);
        await using var peer = await opening.WaitAsync(ct);
        await BindInboundAsync(wire, node.ResolveContract(typeof(INodeV5Counter)).Contract, nameof(INodeV5Counter.Add));

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        clock.Creating = (tick, state) =>
        {
            entered.TrySetResult();
            resume.Wait(ct);
            if (timeout) tick(state);
            throw new InvalidOperationException("Timer setup failed after a prior terminal.");
        };
        byte[] body = [.. I64(0x1000001), .. I64(100_000_000), 0, 0, .. I32(41)];
        try
        {
            await wire.WriteAsync(4, 1, 1, body);
            await entered.Task.WaitAsync(ct);
            // The first request owns 22 bytes until the paused callback returns.
            // A full-size second frame cannot create another dispatch.
            await wire.WriteAsync(4, 1, 2, [.. body, .. new byte[256 - body.Length]]);
            (await wire.ReadAsync(5, 1, 2)).End([.. I32((int)SharpLinkErrorCode.ResourceExhausted), .. new byte[4]]);
            if (!timeout) await wire.WriteAsync(6, 1, 1, []);
            await wire.WriteAsync(14, 1, 1, [42]);
            (await wire.ReadAsync(15, 1, 1)).End([42]);
        }
        finally { resume.Set(); }

        var code = timeout ? SharpLinkErrorCode.DeadlineExceeded : SharpLinkErrorCode.Cancelled;
        (await wire.ReadAsync(5, 1, 1)).End([.. I32((int)code), .. new byte[4]]);
        await wire.WriteAsync(4, 1, 3, body);
        (await wire.ReadAsync(5, 1, 3)).End([.. new byte[8], .. I32(42)]);
        var drain = peer.InitiateGoAwayAsync(ct).AsTask();
        (await wire.ReadAsync(10, 1, 0)).End(I64(3));
        await wire.WriteAsync(10, 0, 0, I64(0));
        (await wire.ReadAsync(11, 1, 0)).End([]);
        await wire.WriteAsync(11, 0, 0, []);
        await drain.WaitAsync(ct);
        Check(node.AdmissionSnapshot == default, "Timer setup retained a call.");
    }
}
