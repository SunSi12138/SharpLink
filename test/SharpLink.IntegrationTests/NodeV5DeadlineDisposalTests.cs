using System.IO.Pipelines;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    private sealed class FailingDeadlineDisposalClock : TimeProvider
    {
        private int _armed, _disposals;
        internal void FailNextCall() => Volatile.Write(ref _armed, 1);
        internal int Disposals => Volatile.Read(ref _disposals);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            // Leave handshake, writer progress and test guards alone.
            return state is DeadlineCancellation && Interlocked.Exchange(ref _armed, 0) == 1
                ? new FailingTimer(this, timer) : timer;
        }

        private sealed class FailingTimer(FailingDeadlineDisposalClock clock, ITimer timer) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => timer.Change(dueTime, period);
            public ValueTask DisposeAsync() => timer.DisposeAsync();
            public void Dispose()
            {
                timer.Dispose();
                Interlocked.Increment(ref clock._disposals);
                throw new InvalidOperationException("Injected deadline timer cleanup failure.");
            }
        }
    }

    [Test]
    public async Task FaultingDeadlineTimerReleasesTheOutboundSlotAndAllowsGoAway()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var clock = new FailingDeadlineDisposalClock();
        var incoming = new Pipe();
        var outgoing = new Pipe();
        await using var remote = new DrainPipe(outgoing, incoming);
        await using var node = SharpLinkNode.CreateBuilder().UseLimits(new() { MaxCalls = 1 })
            .ConfigureRuntime(b => b.UseTimeProvider(clock))
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(incoming, outgoing))).AllowAnonymous("wire").Build();
        var wire = new WirePeer(remote, ct);
        await using var peer = await OpenBudgetPeerAsync(node, wire, ct);
        var proxy = peer.CreateProxy<INodeV5Counter>();
        var preparing = proxy.PrepareAsync(TimeSpan.FromSeconds(10), ct).AsTask();
        await wire.GrantAsync(0, 1, node.ResolveContract(typeof(INodeV5Counter)).Contract, 0x1000001);
        await preparing.WaitAsync(ct);

        clock.FailNextCall();
        for (int id = 1; id <= 2; id++)
        {
            var pending = proxy.Service.Add(id, ct).AsTask();
            if (pending.IsCompleted) await pending; // Surface an immediate capacity rejection.
            await wire.ReadAsync(4, 0, id);
            // The writer cannot send this Pong until it has settled the request flush.
            await wire.WriteAsync(14, 1, id, [42]);
            (await wire.ReadAsync(15, 1, id)).End([42]);
            await wire.WriteAsync(5, 0, id, [.. new byte[8], .. I32(40 + id)]);
            Check(await pending.WaitAsync(ct) == 40 + id && clock.Disposals == 1,
                "Timer cleanup changed the result or failed to release the first call exactly once.");
        }

        var drain = peer.InitiateGoAwayAsync(ct).AsTask();
        (await wire.ReadAsync(10, 1, 0)).End(I64(0));
        await wire.WriteAsync(10, 0, 0, I64(2));
        (await wire.ReadAsync(11, 1, 0)).End([]);
        await wire.WriteAsync(11, 0, 0, []);
        await drain.WaitAsync(ct);
        await peer.Completion.WaitAsync(ct);
    }

    [Test]
    public async Task FaultingDeadlineTimerReleasesTheInboundDisconnectWaiter()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var clock = new FailingDeadlineDisposalClock();
        var incoming = new Pipe();
        var outgoing = new Pipe();
        await using var remote = new DrainPipe(outgoing, incoming);
        var node = SharpLinkNode.CreateBuilder().ConfigureRuntime(b => b.UseTimeProvider(clock))
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(incoming, outgoing))).AllowAnonymous("wire").Build();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var counter = new Counter(1)
        {
            Nested = async (value, _) =>
            {
                entered.TrySetResult();
                await resume.Task.WaitAsync(ct);
                return value;
            }
        };
        try
        {
            await using var service = await node.CreateServiceAsync<INodeV5Counter>(counter, Expose.On("wire"), ct);
            var wire = new WirePeer(remote, ct);
            var peer = await OpenBudgetPeerAsync(node, wire, ct);
            await BindInboundAsync(wire, node.ResolveContract(typeof(INodeV5Counter)).Contract, nameof(INodeV5Counter.Add));
            clock.FailNextCall();
            try
            {
                await wire.WriteAsync(4, 1, 1, [.. I64(0x1000001), .. I64(100_000_000), 0, 0, .. I32(41)]);
                await entered.Task.WaitAsync(ct);
                await remote.Output.CompleteAsync();
                // Transport disposal follows the disconnect snapshot and precedes the join.
                var eof = await remote.Input.ReadAsync(ct);
                var closed = eof.IsCompleted && eof.Buffer.IsEmpty;
                remote.Input.AdvanceTo(eof.Buffer.End);
                Check(closed && !peer.Completion.IsCompleted && clock.Disposals == 0,
                    "The session did not keep the handler alive through disconnect.");
            }
            finally { resume.TrySetResult(); }
            await peer.Completion.WaitAsync(ct);
            Check(clock.Disposals == 1 && node.AdmissionSnapshot.Active == 0,
                "Shutdown did not finish the captured inbound call exactly once.");
        }
        // A broken join also blocks node disposal. Bound both observations.
        finally { await node.DisposeAsync().AsTask().WaitAsync(ct); }
    }
}
