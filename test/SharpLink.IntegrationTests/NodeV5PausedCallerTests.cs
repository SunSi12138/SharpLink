using System.IO.Pipelines;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test, MatrixDataSource, NotInParallel]
    public Task APausedReaderObservesCancellationBeforeReturningCredit(
        [Matrix("empty", "unmatched", "matched")] string chain, [Matrix(false, true)] bool cancelConsumer)
        => CheckPausedCancellationAsync(chain, cancelConsumer, inBatch: false);

    [Test, MatrixDataSource, NotInParallel]
    public Task APausedReaderObservesCancellationInsideAPartialBatch(
        [Matrix("empty", "unmatched", "matched")] string chain, [Matrix(false, true)] bool cancelConsumer)
        => CheckPausedCancellationAsync(chain, cancelConsumer, inBatch: true);

    private static async Task CheckPausedCancellationAsync(string chain, bool cancelConsumer, bool inBatch)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        using var caller = new CancellationTokenSource();
        using var consumer = new CancellationTokenSource();
        var signal = cancelConsumer ? consumer : caller;
        var incoming = new Pipe();
        var outgoing = new Pipe();
        await using var remote = new DrainPipe(outgoing, incoming);
        await using var node = SharpLinkNode.CreateBuilder()
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(incoming, outgoing))).AllowAnonymous("wire").Build();
        if (chain == "unmatched")
            await node.ReplaceInterceptorsAsync([SharpLinkInterceptorRegistration.RequestMessages<int>(
                static (_, _) => throw new InvalidOperationException("The download has no input stream."))], outbound: true);
        if (chain == "matched")
            await node.ReplaceInterceptorsAsync([SharpLinkInterceptorRegistration.Around<int, IAsyncEnumerable<int>>(
                static (value, _, next) => next.InvokeAsync(value))], outbound: true);
        var wire = new WirePeer(remote, ct);
        await using var peer = await OpenBudgetPeerAsync(node, wire, ct);
        var contract = node.ResolveContract(typeof(INodeV5Counter)).Contract;
        var proxy = peer.GetProxy<INodeV5Counter>();
        using var samples = new FailureSamples();
        await using var reader = proxy.Count(3, caller.Token).GetAsyncEnumerator(consumer.Token);
        var first = reader.MoveNextAsync().AsTask();
        await wire.GrantAsync(0, 1, contract, 0x1000001);
        await wire.ReadAsync(4, 0, 1);
        (await wire.ReadAsync(9, 0, 1)).End([0, 0]);
        await wire.WriteAsync(7, 0, 1, [0, 0, .. I32(42)]);
        Check(await first.WaitAsync(ct) && reader.Current == 42, "The first response was not delivered.");

        if (inBatch)
        {
            var second = reader.MoveNextAsync().AsTask();
            (await wire.ReadAsync(9, 0, 1)).End([0, 0, 16, 0]);
            await wire.WriteAsync(7, 0, 1, [0, 0, .. I32(43)]);
            Check(await second.WaitAsync(ct) && reader.Current == 43 && peer.ReservedStreamBytes > 0,
                "The second item did not leave a partial batch.");
        }

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        await using var registration = signal.Token.Register(() =>
        {
            entered.TrySetResult();
            release.Wait(ct);
        });
        var cancellation = signal.CancelAsync();
        Task<bool>? next = null;
        try
        {
            await entered.Task.WaitAsync(ct);
            next = reader.MoveNextAsync().AsTask();
            // Neither another item nor an application callback is needed to reach Cancel.
            using var receipt = CancellationTokenSource.CreateLinkedTokenSource(ct);
            receipt.CancelAfter(TimeSpan.FromSeconds(5));
            (await new WirePeer(remote, receipt.Token).ReadAsync(6, 0, 1)).End([]);
            await ExpectAsync<OperationCanceledException>(() => next.WaitAsync(ct),
                error => error.CancellationToken == signal.Token);
            Check(!cancellation.IsCompleted, "The reader waited for a blocked application callback.");
        }
        finally
        {
            release.Set();
            await cancellation.WaitAsync(ct);
            if (next != null)
            {
                try { await next.WaitAsync(ct); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            }
        }

        await wire.WriteAsync(14, 1, 1, [42]);
        (await wire.ReadAsync(15, 1, 1)).End([42]);
        CheckFailureEvent(samples.Calls.Single(), SharpLinkErrorCode.Cancelled, "Stream", "caller", true);
        CheckFailureEvent(samples.Attempts.Single(), SharpLinkErrorCode.Cancelled, "Stream", "caller", true);
        Check(peer.IsActive && peer.ReservedStreamBytes == 0, "The paused reader retained an output reservation.");
    }
}
