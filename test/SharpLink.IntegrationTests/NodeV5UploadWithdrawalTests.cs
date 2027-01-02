using System.IO.Pipelines;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task UploadWithdrawalKeepsSubmittedPrefixAndSuppressesUnsentItemsAndEnd(bool oneWay)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var caller = new CancellationTokenSource();
        var ct = guard.Token;
        var incoming = new Pipe();
        var outgoing = new Pipe(new PipeOptions(pauseWriterThreshold: 256, resumeWriterThreshold: 128));
        await using var remote = new DrainPipe(outgoing, incoming);
        await using var node = SharpLinkNode.CreateBuilder()
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(incoming, outgoing))).AllowAnonymous("wire").Build();
        var wire = new WirePeer(remote, ct);
        await using var peer = await OpenBudgetPeerAsync(node, wire, ct);
        var contract = node.ResolveContract(oneWay ? typeof(IEmitV5) : typeof(IObservedRead)).Contract;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int disposals = 0;

        async IAsyncEnumerable<int> Upload([EnumeratorCancellation] CancellationToken token = default)
        {
            using var registration = token.Register(() => cancelled.TrySetResult());
            try
            {
                yield return 1;
                if (!oneWay)
                {
                    yield return 2;
                    yield return 3;
                }
                entered.TrySetResult();
                // Ignore cancellation during the final MoveNext.
                await resume.Task.WaitAsync(ct);
            }
            finally { Interlocked.Increment(ref disposals); }
        }

        var reply = oneWay ? null : peer.GetProxy<IObservedRead>().Skip(Upload(), caller.Token).AsTask();
        var notification = oneWay ? peer.GetProxy<IEmitV5>().PostAsync(Upload(), caller.Token).AsTask() : null;
        Retirement retirement;
        await wire.GrantAsync(0, 1, contract, 0x1000001);
        await wire.ReadAsync(4, 0, 1);
        await wire.WriteAsync(9, 0, 1, [1, 0]);
        (await wire.ReadAsync(7, 0, 1)).End([1, 0, .. I32(1)]);

        // A full Pong holds the writer while the producer queues a second
        // window. The incoming response can still stop that producer.
        if (!oneWay) await wire.WriteAsync(14, 1, 1, new byte[240]);
        var held = oneWay ? default : await remote.Input.ReadAtLeastAsync(256, ct);
        try
        {
            await wire.WriteAsync(9, 0, 1, oneWay ? [1, 0] : [1, 0, 3, 0]);
            await entered.Task.WaitAsync(ct);
            if (oneWay)
            {
                await caller.CancelAsync();
                await ExpectAsync<OperationCanceledException>(() => notification!.WaitAsync(ct),
                    error => error.CancellationToken == caller.Token);
                (await wire.ReadAsync(6, 0, 1)).End([]);
            }
            else
            {
                await wire.WriteAsync(5, 0, 1, [.. new byte[8], .. I32(42)]);
                Check(await reply!.WaitAsync(ct) == 42, "The early result waited for queued input.");
            }
            await cancelled.Task.WaitAsync(ct);
            retirement = (await node.ReplaceInterceptorsAsync([], outbound: true, cancellationToken: ct)).Retirement;
            Check(retirement.RemainingStreams == 1 && disposals == 0, "The producer lease ended during MoveNext.");
        }
        finally
        {
            if (!oneWay) remote.Input.AdvanceTo(held.Buffer.End);
            resume.TrySetResult();
        }
        await retirement.WaitAsync(ct);
        // The writer has settled every item receipt. No unsent item or End
        // may have followed the remote result or the local Cancel.
        await wire.WriteAsync(14, 1, 2, [42]);
        (await wire.ReadAsync(15, 1, 2)).End([42]);
        Check(disposals == 1 && peer.IsActive, "The upload did not release exactly once on a usable session.");
        peer.Abort();
    }
}
