using System.IO.Pipelines;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    [Arguments(0)]
    [Arguments(1)]
    public async Task DisconnectJoinsEveryCapturedInvocationThroughTimerDisposal(int held)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var clock = new RetryCancellationClock();
        var incoming = new Pipe();
        var outgoing = new Pipe();
        await using var remote = new DrainPipe(outgoing, incoming);
        var node = SharpLinkNode.CreateBuilder().ConfigureRuntime(b => b.UseTimeProvider(clock))
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(incoming, outgoing))).AllowAnonymous("wire").Build();
        static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new[] { Signal(), Signal() };
        var resume = new[] { Signal(), Signal() };
        var disposing = new[] { Signal(), Signal() };
        using var release = new ManualResetEventSlim();
        int disposals = 0;
        var counter = new Counter(0)
        {
            Nested = async (value, _) =>
            {
                entered[value].SetResult();
                await resume[value].Task.WaitAsync(ct);
                return value;
            }
        };
        try
        {
            await using var service = await node.CreateServiceAsync<INodeV5Counter>(counter, Expose.On("wire"), ct);
            var wire = new WirePeer(remote, ct);
            var peer = await OpenBudgetPeerAsync(node, wire, ct);
            await BindInboundAsync(wire, node.ResolveContract(typeof(INodeV5Counter)).Contract, nameof(INodeV5Counter.Add));
            try
            {
                for (int i = 0; i < 2; ++i)
                {
                    int index = i;
                    clock.OnDispose = () =>
                    {
                        disposing[index].TrySetResult();
                        if (index == held) release.Wait(ct);
                        Interlocked.Increment(ref disposals);
                    };
                    await wire.WriteAsync(4, 1, i + 1, [.. I64(0x1000001), .. I64(100_000_000), 0, 0, .. I32(i)]);
                    await entered[i].Task.WaitAsync(ct);
                }
                await remote.Output.CompleteAsync();
                var eof = await remote.Input.ReadAsync(ct);
                bool closed = eof.IsCompleted && eof.Buffer.IsEmpty;
                remote.Input.AdvanceTo(eof.Buffer.End);
                Check(closed && node.AdmissionSnapshot.Active == 2 && !peer.Completion.IsCompleted,
                    "The transport did not close with both incoming handlers still active.");

                // Timer disposal starts after removal from the incoming table.
                // Keep the first cleanup blocked while the other handler exits.
                resume[held].SetResult();
                await disposing[held].Task.WaitAsync(ct);
                Check(node.AdmissionSnapshot.Active == 1 && !peer.Completion.IsCompleted,
                    "One detached cleanup released an unrelated handler.");
                resume[1 - held].SetResult();
                await disposing[1 - held].Task.WaitAsync(ct);
                Check(node.AdmissionSnapshot.Active == 0 && !peer.Completion.IsCompleted,
                    "The session joined only the service leases or the incoming table.");
            }
            finally
            {
                release.Set();
                foreach (var signal in resume) signal.TrySetResult();
            }
            await peer.Completion.WaitAsync(ct);
            Check(Volatile.Read(ref disposals) == 2, "Both captured timers must be disposed exactly once.");
        }
        finally { await node.DisposeAsync().AsTask().WaitAsync(ct); }
    }
}
