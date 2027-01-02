using System.IO.Pipelines;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    private sealed class PreparationTimerClock(TimeSpan budget) : TimeProvider
    {
        internal readonly ManualTimeProvider Time = new();
        private int _delayed;
        public override long TimestampFrequency => Time.TimestampFrequency;
        public override long GetTimestamp() => Time.GetTimestamp();
        public override DateTimeOffset GetUtcNow() => Time.GetUtcNow();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            // Only the observer has this budget. Bind and transport timeouts are longer.
            if (dueTime == budget && Interlocked.Exchange(ref _delayed, 1) == 0)
                Time.Advance(TimeSpan.FromSeconds(1));
            return Time.CreateTimer(callback, state, dueTime, period);
        }
    }

    [Test]
    [Arguments(true, false)]
    [Arguments(false, false)]
    [Arguments(true, true)]
    [Arguments(false, true)]
    public async Task PreparationTimerSetupConsumesTheReconnectOrSharedBindBudget(bool reconnect, bool cancel)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var caller = new CancellationTokenSource();
        var ct = guard.Token;
        var budget = TimeSpan.FromSeconds(5);
        var clock = new PreparationTimerClock(budget);
        var requests = new Pipe();
        var replies = new Pipe();
        await using var remote = new DrainPipe(replies, requests);
        await using var node = SharpLinkNode.CreateBuilder().UseLimits(new() { CallTimeout = budget })
            .ConfigureRuntime(b => b.UseTimeProvider(clock))
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(requests, replies)))
            .Authenticate("wire", RolloutIdentity("east")).Build();
        await node.StartAsync(ct);
        var wire = new WirePeer(remote, ct);
        await using var first = reconnect ? null : await OpenDrainPeerAsync(node.OpenSessionAsync("wire", ct), wire, 3, ct);
        var proxy = node.Peers.GetEndpoint("peer", "east").CreateProxy<INodeV5Counter>(new() { WaitForReconnect = true });
        var waiting = proxy.Service.Add(1, caller.Token).AsTask();
        Check(clock.GetTimestamp() == TimeSpan.TicksPerSecond, "The observer did not incur the timer setup delay.");
        var follower = first?.CreateProxy<INodeV5Counter>().PrepareAsync(TimeSpan.FromSeconds(8), ct).AsTask();
        var tick = TimeSpan.FromTicks(1);
        clock.Time.Advance(TimeSpan.FromSeconds(4) - tick);
        Check(!waiting.IsCompleted, "Preparation completed before the original deadline.");
        if (cancel) caller.Cancel();
        else Check(clock.Time.HasActiveTimerAt(budget.Ticks), "Timer setup extended the observer deadline.");
        clock.Time.Advance(tick);
        if (cancel)
            await ExpectAsync<OperationCanceledException>(() => waiting.WaitAsync(ct), e => e.CancellationToken == caller.Token);
        else
        {
            // Freeze time here. No connection change or Bind reply can wake this observer.
            await ExpectAsync<SharpLinkException>(() => waiting.WaitAsync(ct), e => e.Code == SharpLinkErrorCode.DeadlineExceeded);
        }
        Check(!clock.Time.HasActiveTimerAt(TimeSpan.FromSeconds(6).Ticks), "A late observer timer survived cleanup.");

        await using var late = reconnect ? await OpenDrainPeerAsync(node.OpenSessionAsync("wire", ct), wire, 3, ct) : null;
        if (follower != null) Check(!follower.IsCompleted, "The first observer terminated a shared Bind.");
        var contract = node.ResolveContract(typeof(INodeV5Counter)).Contract;
        var fresh = proxy.Service.Add(41, ct).AsTask();
        await wire.GrantAsync(0, 1, contract, 0x1000001);
        if (follower != null) await follower.WaitAsync(ct);
        var request = await wire.ReadAsync(4, 0, 1);
        request.Request(0x1000001 + contract.Methods.TakeWhile(m => m.Name != nameof(INodeV5Counter.Add)).Count());
        request.End(I32(41));
        await wire.WriteAsync(5, 0, 1, [.. new byte[8], .. I32(42)]);
        Check(await fresh.WaitAsync(ct) == 42, "A late session or Bind was unusable by the next call.");
    }
}
