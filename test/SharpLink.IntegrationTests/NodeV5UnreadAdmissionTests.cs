using System.IO.Pipelines;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    public async Task StreamWithoutFirstCreditReleasesTheOnlyPermitAtItsDeadline()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var clock = new InboundBudgetClock();
        var requests = new Pipe();
        var replies = new Pipe();
        await using var remote = new DrainPipe(replies, requests);
        await using var node = SharpLinkNode.CreateBuilder().ConfigureRuntime(b => b.UseTimeProvider(clock))
            .UseLimits(new() { MaxCalls = 1, MaxQueuedCalls = 1 })
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(requests, replies))).AllowAnonymous("wire").Build();
        var unread = new Counter(1);
        var next = new Counter(42);
        int activated = 0;
        await using var service = await node.CreateServiceAsync<INodeV5Counter>(
            _ => Interlocked.Increment(ref activated) == 1 ? unread : next, RpcLifetime.Call, Expose.On("wire"), ct);
        var wire = new WirePeer(remote, ct);
        await using var peer = await OpenBudgetPeerAsync(node, wire, ct);
        var contract = node.ResolveContract(typeof(INodeV5Counter)).Contract;
        await BindInboundAsync(wire, contract, nameof(INodeV5Counter.Count));

        // A generated reader normally sends its first credit alongside the request.
        // Send neither stream any credit while the first owns the only permit.
        var deadline = TimeSpan.FromMilliseconds(500);
        await wire.WriteAsync(4, 1, 1, [.. I64(0x1000001), .. I64(deadline.Ticks), 0, 0, .. I32(1)]);
        while (Volatile.Read(ref activated) == 0) await Task.Delay(1, ct);

        // A Pong confirms reader progress, not admission on a separate
        // dispatch worker. Force both orderings without advancing the budget.
        var preparing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        clock.Creating = (_, _) =>
        {
            preparing.TrySetResult();
            resume.Wait(ct);
        };
        try
        {
            await wire.WriteAsync(4, 1, 2, [.. I64(0x1000001), .. I64(100_000_000), 0, 0, .. I32(1)]);
            await preparing.Task.WaitAsync(ct);
            await wire.WriteAsync(14, 1, 1, [42]);
            (await wire.ReadAsync(15, 1, 1)).End([42]);
            Check(node.AdmissionSnapshot is { Active: 1, Queued: 0, IdentityPartitions: 1 } &&
                activated == 1 && unread.Produced == 0 && unread.Released == 0,
                "Control traffic could not progress independently of admission.");
        }
        finally { resume.Set(); }

        while (node.AdmissionSnapshot.Queued != 1) await Task.Delay(1, ct);
        await wire.WriteAsync(14, 1, 2, [43]);
        (await wire.ReadAsync(15, 1, 2)).End([43]);
        Check(node.AdmissionSnapshot is { Active: 1, Queued: 1, IdentityPartitions: 1 } &&
            activated == 1 && unread.Produced == 0 && unread.Released == 0,
            "The unread stream advanced, lost its lease or blocked control traffic.");

        clock.Time.Advance(deadline);
        (await wire.ReadAsync(5, 1, 1)).End([.. I32((int)SharpLinkErrorCode.DeadlineExceeded), 0, 0, 0, 0]);
        while (Volatile.Read(ref activated) != 2) await Task.Delay(1, ct);
        Check(unread.Produced == 0 && unread.Released == 1 && next.Produced == 0 &&
            node.AdmissionSnapshot is { Active: 1, Queued: 0, IdentityPartitions: 1 },
            "The queued producer resumed before physical cleanup or without credit.");

        await wire.WriteAsync(9, 1, 2, [0, 0]);
        (await wire.ReadAsync(7, 1, 2)).End([0, 0, .. I32(42)]);
        await wire.WriteAsync(9, 1, 2, [0, 0]);
        (await wire.ReadAsync(8, 1, 2)).End([0, 0]);
        (await wire.ReadAsync(5, 1, 2)).End(new byte[8]);
        while (node.AdmissionSnapshot.Active != 0) await Task.Delay(1, ct);
        Check(next.Produced == 1 && next.Released == 1 && node.AdmissionSnapshot == default &&
            node.AdmissionRejections == default && peer.IsActive && peer.ReservedStreamBytes == 0,
            "The resumed stream leaked capacity or terminated its session.");
        peer.Abort();
    }
}
