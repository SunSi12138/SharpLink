using System.IO.Pipelines;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    private sealed class RetryCancellationClock : TimeProvider
    {
        internal readonly ManualTimeProvider Inner = new();
        internal Action? OnDelay, OnDispose, DuringCancelRead;
        internal int CancelReads;
        private int _cancelThread, _sampleThread;
        private CancellationTokenSource? _cancelOnSample;

        public override long TimestampFrequency => Inner.TimestampFrequency;
        public override DateTimeOffset GetUtcNow() => Inner.GetUtcNow();

        public override long GetTimestamp()
        {
            var now = Inner.GetTimestamp();
            if (Volatile.Read(ref _cancelThread) == Environment.CurrentManagedThreadId)
            {
                Interlocked.Increment(ref CancelReads);
                Interlocked.Exchange(ref DuringCancelRead, null)?.Invoke();
            }
            else if (_sampleThread == Environment.CurrentManagedThreadId &&
                Interlocked.Exchange(ref _cancelOnSample, null) is { } caller) Cancel(caller);
            return now;
        }

        internal void CancelOnNextRead(CancellationTokenSource caller)
        {
            _sampleThread = Environment.CurrentManagedThreadId;
            _cancelOnSample = caller;
        }

        internal void Cancel(CancellationTokenSource caller)
        {
            Volatile.Write(ref _cancelThread, Environment.CurrentManagedThreadId);
            try { caller.Cancel(); }
            finally { Volatile.Write(ref _cancelThread, 0); }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = Inner.CreateTimer(callback, state, dueTime, period);
            if (dueTime == TimeSpan.FromMilliseconds(10) && period == Timeout.InfiniteTimeSpan)
                Interlocked.Exchange(ref OnDelay, null)?.Invoke();
            return state is DeadlineCancellation && Interlocked.Exchange(ref OnDispose, null) is { } dispose
                ? new DisposalTimer(timer, dispose) : timer;
        }

        private sealed class DisposalTimer(ITimer timer, Action dispose) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => timer.Change(dueTime, period);
            public ValueTask DisposeAsync() { Dispose(); return default; }
            public void Dispose()
            {
                timer.Dispose();
                dispose();
            }
        }
    }

    [Test, NotInParallel]
    [Arguments("expired")]
    [Arguments("backoff")]
    [Arguments("reentry")]
    public async Task RetryCancellationKeepsTheFirstSignalAcrossClockCallbacks(string phase)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        using var caller = new CancellationTokenSource();
        var clock = new RetryCancellationClock();
        var cutoff = TimeSpan.FromMilliseconds(100);
        var requests = new Pipe();
        var replies = new Pipe();
        await using var remote = new DrainPipe(replies, requests);
        await using var node = SharpLinkNode.CreateBuilder()
            .UseLimits(new()
            {
                SendBytes = 1024,
                ControlReserve = 64,
                ResponseReserve = 64,
                CallTimeout = cutoff,
                MaxIdempotentAttempts = 2
            })
            .ConfigureRuntime(b => b.UseTimeProvider(clock))
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(requests, replies))).AllowAnonymous("wire").Build();
        var wire = new WirePeer(remote, ct);
        await using var peer = await OpenBudgetPeerAsync(node, wire, ct);
        var proxy = peer.CreateProxy<IObservedRead>();
        var contract = node.ResolveContract(typeof(IObservedRead)).Contract;
        var preparing = proxy.PrepareAsync(TimeSpan.FromSeconds(5), ct).AsTask();
        await wire.GrantAsync(0, 1, contract, 0x1000001);
        await preparing.WaitAsync(ct);

        bool expired = phase == "expired";
        using var samples = new FailureSamples(activity =>
        {
            if (!expired || activity.OperationName != "rpc.attempt" || caller.IsCancellationRequested) return;
            // Fire the attempt deadline first. A failing sample on the cancellation
            // stack cannot erase that evidence. Other clock reads remain valid.
            clock.Inner.Advance(TimeSpan.FromMilliseconds(101));
            clock.DuringCancelRead = () => throw new InvalidOperationException("Cancellation clock failed.");
            clock.Cancel(caller);
        });
        if (phase == "backoff")
        {
            clock.OnDelay = () =>
            {
                // The delay factory has not returned, so the retry cannot resume.
                // Model preemption after sampling 91 ms. If cancellation never
                // samples, deliver the same deadline tick immediately afterwards.
                clock.Inner.Advance(TimeSpan.FromMilliseconds(91));
                clock.DuringCancelRead = () => clock.Inner.Advance(TimeSpan.FromMilliseconds(10));
                clock.Cancel(caller);
                Interlocked.Exchange(ref clock.DuringCancelRead, null)?.Invoke();
            };
        }

        var pending = proxy.Service.Read(expired ? [42] : new byte[1024], caller.Token).AsTask();
        if (expired)
        {
            var first = await wire.ReadAsync(4, 0, 1);
            first.Request(0x1000001 + contract.Methods.TakeWhile(m => m.Name != nameof(IObservedRead.Read)).Count());
            // Settle the request receipt before advancing the attempt timer.
            await wire.WriteAsync(14, 1, 1, [42]);
            (await wire.ReadAsync(15, 1, 1)).End([42]);
            await wire.WriteAsync(5, 0, 1, [9, 0, 0, 0, 5, 0, 0, 0, 1]);
        }
        else if (phase == "reentry")
        {
            Check(clock.Inner.HasActiveTimerAt(TimeSpan.FromMilliseconds(10).Ticks),
                "Cancellation did not run during backoff.");
            // A time source can cancel the caller while the circuit holds its
            // gate. Count recursive reads instead of hanging on a nonreentrant lock.
            var circuit = new TargetDialCircuit(new([]) { DialFailureThreshold = 1 }, clock);
            var generation = await circuit.EnterAsync(ct);
            clock.CancelOnNextRead(caller);
            circuit.Complete(generation, false);
            Check(caller.IsCancellationRequested, "The circuit did not sample the clock.");
        }
        await CheckRetrySignalsAsync(pending, samples, expiredFirst: expired, submitted: expired, caller.Token, ct);
        if (phase == "reentry")
            Check(clock.CancelReads == 0, "Cancellation recursively entered the clock.");
        else
            Check(clock.Inner.GetTimestamp() == TimeSpan.FromMilliseconds(101).Ticks, "The cutoff was not crossed.");
        Check(peer.IsActive && !clock.Inner.HasActiveTimerAt(TimeSpan.FromMilliseconds(10).Ticks) &&
            !clock.Inner.HasActiveTimerAt(cutoff.Ticks), "The retry closed the session or retained a timer.");
    }

    [Test, NotInParallel]
    public async Task DisposingCompletedRetryBudgetIgnoresCallerCancellationWithoutReadingTheClock()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var caller = new CancellationTokenSource();
        var clock = new RetryCancellationClock();
        await using var node = SharpLinkNode.CreateBuilder().UseLimits(new() { MaxIdempotentAttempts = 2 })
            .ConfigureRuntime(b => b.UseTimeProvider(clock)).Build();
        await node.ReplaceInterceptorsAsync([SharpLinkInterceptorRegistration.Around<int, int>(
            (value, _, _) => new(value))], outbound: true);
        await node.StartAsync(guard.Token);
        var channel = new PeerChannel(node, static () => [], new(1, default, []), null);
        var method = new RpcMethodDescriptor(1, 1, RpcMethodKind.Unary, true, false, false, null, IsIdempotent: true);
        var codec = channel.RuntimeContext.Codecs.GetCodec<int>();
        // The interceptor returns directly. Only the logical budget owns a
        // deadline timer, and it is already disposed when this callback runs.
        var timers = clock.Inner.ActiveTimerCount;
        clock.OnDispose = () => clock.Cancel(caller);
        var result = await channel.InvokeUnaryAsync(method, 42, codec, codec, null, caller.Token)
            .AsTask().WaitAsync(guard.Token);
        Check(result == 42 && caller.IsCancellationRequested, "The interceptor did not finish through disposal.");
        Check(clock.CancelReads == 0, "A disposed budget entered the clock on cancellation.");
        Check(clock.Inner.ActiveTimerCount == timers, "The completed budget retained its timer.");
    }
}
