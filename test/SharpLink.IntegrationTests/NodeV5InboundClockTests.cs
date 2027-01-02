using System.IO.Pipelines;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    private sealed class InboundClock : TimeProvider
    {
        internal Action? OnTimestamp, OnTimer, OnRate;
        internal long Now;
        public override long TimestampFrequency
        {
            get
            {
                Interlocked.Exchange(ref OnRate, null)?.Invoke();
                return TimeSpan.TicksPerSecond;
            }
        }

        public override long GetTimestamp()
        {
            var sample = Now;
            Interlocked.Exchange(ref OnTimestamp, null)?.Invoke();
            return sample;
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (state is DeadlineCancellation) Interlocked.Exchange(ref OnTimer, null)?.Invoke();
            return base.CreateTimer(callback, state, dueTime, period);
        }
    }

    [Test]
    [Arguments("deadline")]
    [Arguments("timer")]
    [Arguments("timer-error")]
    [Arguments("rate")]
    [Arguments("cancel")]
    [Arguments("elapsed")]
    public async Task InboundClocksLeaveTheReaderFreeAndKeepDrainedBehindTheTerminal(string stage)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var requests = new Pipe();
        var replies = new Pipe();
        var clock = new InboundClock();
        await using var remote = new DrainPipe(replies, requests);
        await using var node = SharpLinkNode.CreateBuilder().ConfigureRuntime(b => b.UseTimeProvider(clock))
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(requests, replies))).AllowAnonymous("wire").Build();
        int activations = 0;
        await using var service = await node.CreateServiceAsync<INodeV5Counter>(_ =>
        {
            Interlocked.Increment(ref activations);
            return new Counter(1);
        }, RpcLifetime.Call, Expose.On("wire"), ct);
        var wire = new WirePeer(remote, ct);
        await using var peer = await OpenBudgetPeerAsync(node, wire, ct);
        await BindInboundAsync(wire, node.ResolveContract(typeof(INodeV5Counter)).Contract, nameof(INodeV5Counter.Add));

        Task? drain = null;
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        void StartDrain() => drain = peer.InitiateGoAwayAsync(ct).AsTask();
        void Pause()
        {
            if (stage == "rate")
            {
                // Only wait for the synchronous start. The close itself needs
                // this request's terminal and the remote acknowledgement.
                var thread = new Thread(StartDrain) { IsBackground = true };
                thread.Start();
                entered.TrySetResult(thread.Join(TimeSpan.FromSeconds(3)));
            }
            else
            {
                // A recursive send lock alone cannot fence a reentrant drain.
                StartDrain();
                entered.TrySetResult(true);
            }
            resume.Wait(ct);
            if (stage == "timer-error") throw new InvalidOperationException("Cannot arm the deadline.");
            if (stage == "elapsed") clock.Now += TimeSpan.FromSeconds(11).Ticks;
        }

        if (stage == "deadline") clock.OnTimestamp = Pause;
        else if (stage == "rate") clock.OnTimer = () => clock.OnRate = Pause;
        else clock.OnTimer = Pause;
        try
        {
            await wire.WriteAsync(4, 1, 1, [.. I64(0x1000001), .. I64(100_000_000), 0, 0, .. I32(41)]);
            Check(await entered.Task.WaitAsync(ct), "The admission clock held the session send lock.");
            (await wire.ReadAsync(10, 1, 0)).End(I64(1));
            await wire.WriteAsync(10, 0, 0, I64(0));
            if (stage == "cancel") await wire.WriteAsync(6, 1, 1, []);
            await wire.WriteAsync(14, 1, 1, [42]);
            (await wire.ReadAsync(15, 1, 1).WaitAsync(TimeSpan.FromSeconds(3), ct)).End([42]);
            Check(node.AdmissionSnapshot == default && !drain!.IsCompleted,
                "The paused request entered admission or disappeared from the drain.");
        }
        finally { resume.Set(); }

        var expected = stage switch
        {
            "cancel" => SharpLinkErrorCode.Cancelled,
            "elapsed" => SharpLinkErrorCode.DeadlineExceeded,
            "timer-error" => SharpLinkErrorCode.RemoteError,
            _ => SharpLinkErrorCode.Unknown
        };
        var ok = expected == SharpLinkErrorCode.Unknown;
        (await wire.ReadAsync(5, 1, 1)).End(ok ? [.. new byte[8], .. I32(42)] : [.. I32((int)expected), .. new byte[4]]);
        (await wire.ReadAsync(11, 1, 0)).End([]);
        await wire.WriteAsync(11, 0, 0, []);
        await drain!.WaitAsync(ct);
        await peer.Completion.WaitAsync(ct);
        Check(activations == (ok ? 1 : 0) && node.AdmissionSnapshot == default,
            "A late admission activated a handler or failed to release its lease.");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task InboundRateClockFailureHonorsAnEarlierCancel(bool cancel)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var requests = new Pipe();
        var replies = new Pipe();
        var clock = new InboundClock();
        await using var remote = new DrainPipe(replies, requests);
        await using var node = SharpLinkNode.CreateBuilder().ConfigureRuntime(b => b.UseTimeProvider(clock))
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(requests, replies))).AllowAnonymous("wire").Build();
        await using var service = await node.CreateServiceAsync<INodeV5Counter>(new Counter(1), Expose.On("wire"), ct);
        var wire = new WirePeer(remote, ct);
        await using var peer = await OpenBudgetPeerAsync(node, wire, ct);
        await BindInboundAsync(wire, node.ResolveContract(typeof(INodeV5Counter)).Contract, nameof(INodeV5Counter.Add));

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        // Arm after deadline creation so the failure occurs in admission.
        clock.OnTimer = () => clock.OnRate = () =>
        {
            entered.TrySetResult();
            resume.Wait(ct);
            throw new InvalidOperationException("Rate sampling failed.");
        };
        try
        {
            await wire.WriteAsync(4, 1, 1, [.. I64(0x1000001), .. I64(300_000_000), 0, 0, .. I32(41)]);
            await entered.Task.WaitAsync(ct);
            if (cancel) await wire.WriteAsync(6, 1, 1, []);
            // Pong proves the sole reader has processed the preceding Cancel.
            await wire.WriteAsync(14, 1, 1, [42]);
            (await wire.ReadAsync(15, 1, 1)).End([42]);
        }
        finally { resume.Set(); }

        var code = cancel ? SharpLinkErrorCode.Cancelled : SharpLinkErrorCode.RemoteError;
        (await wire.ReadAsync(5, 1, 1)).End([.. I32((int)code), .. new byte[4]]);
        await FinishInboundWireAsync(peer, wire, ct);
        Check(node.AdmissionSnapshot == default, "A failed rate sample retained a lease or waiter.");
    }
}
