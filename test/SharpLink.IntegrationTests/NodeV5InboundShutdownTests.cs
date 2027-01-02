using System.IO.Pipelines;
using System.Reflection;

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
        var transport = new ObservedClosePipe(incoming, outgoing);
        await using var remote = new DrainPipe(outgoing, incoming);
        var node = SharpLinkNode.CreateBuilder().ConfigureRuntime(b => b.UseTimeProvider(clock))
            .Dial("wire", () => new DrainPipeFactory(transport)).AllowAnonymous("wire").Build();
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
                await transport.Resumed.Task.WaitAsync(ct);
                var (registered, join) = Cleanup(peer);
                Check(closed && node.AdmissionSnapshot.Active == 2 && !peer.Completion.IsCompleted &&
                    registered == 2 && join is { IsCompleted: false },
                    "The transport did not close with both incoming handlers awaiting cleanup.");

                // Timer disposal starts after removal from the incoming table.
                // Keep the first cleanup blocked while the other handler exits.
                resume[held].SetResult();
                await disposing[held].Task.WaitAsync(ct);
                Check(node.AdmissionSnapshot.Active == 1 && !peer.Completion.IsCompleted,
                    "One detached cleanup released an unrelated handler.");
                resume[1 - held].SetResult();
                await disposing[1 - held].Task.WaitAsync(ct);
                // Dispose signals on entry. Wait until the free timer has
                // returned and FinishCleanup has published the decrement.
                while (Cleanup(peer).Pending == 2) await Task.Delay(1, ct);
                Check(Cleanup(peer).Pending == 1 && !join!.IsCompleted && !peer.Completion.IsCompleted &&
                    node.AdmissionSnapshot.Active == 0 && Volatile.Read(ref disposals) == 1,
                    "The cleanup join completed while a detached timer was still blocked.");
            }
            finally
            {
                release.Set();
                foreach (var signal in resume) signal.TrySetResult();
            }
            await peer.Completion.WaitAsync(ct);
            Check(Volatile.Read(ref disposals) == 2 && Cleanup(peer) is (0, { IsCompletedSuccessfully: true }),
                "Both captured timers must be disposed exactly once before the join completes.");
        }
        finally { await node.DisposeAsync().AsTask().WaitAsync(ct); }

        // Inspect the actual shutdown waiter without creating one from the test.
        static (int Pending, Task? Join) Cleanup(PeerSession session)
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var inbound = typeof(PeerSession).GetField("_inbound", flags)!.GetValue(session)!;
            object? Read(string name) => inbound.GetType().GetField(name, flags)!.GetValue(inbound);
            lock ((Lock)Read("_gate")!)
                return ((int)Read("_pendingCleanup")!, (Read("_cleanedUp") as TaskCompletionSource)?.Task);
        }
    }
}
